using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.InteropServices;
using System.Text.Json;
using ComTool.Hosts.Abstractions;
using ComTool.Protocol;
using Microsoft.CSharp.RuntimeBinder;
using RuntimeBinder = Microsoft.CSharp.RuntimeBinder.Binder;

namespace ComTool.Hosts.Illustrator;

internal static class IllustratorComReadBridge
{
    private const int MaxCachedGetters = 1024;
    private static readonly object GetterCacheGate = new();

    private static readonly ConcurrentDictionary<string, Func<object, object?>> Getters =
        new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<CallKey, Func<object, object?[], object?>> Invokers =
        new();

    private static readonly HashSet<string> ReadOnlyMethods =
        new(StringComparer.Ordinal)
        {
            "GetActiveArtboardIndex",
            "GetNumSelectedArtboard",
            "GetByName",
            "GetPageItemFromUuid",
            "IsViewClippedToArtboards"
        };

    public static JsonElement Get(object root, string path)
    {
        var segments = ComAutomationPath.ParseRead(path);
        var owned = new HashSet<object>(ReferenceEqualityComparer.Instance);
        try
        {
            var current = Resolve(root, segments, segments.Length, path, owned);
            var budget = 65536;
            return JsonSerializer.SerializeToElement(ToPlain(current, root, 0, owned, ref budget));
        }
        finally { ReleaseOwned(owned); }
    }

    public static JsonElement CallRead(
        object root,
        string path,
        JsonElement argsElement)
    {
        var segments = ComAutomationPath.ParseRead(path);
        var final = segments[^1];
        if (final.Index is not null)
            throw new ArgumentException(
                "Read-call target cannot include an index on the method segment.",
                nameof(path));
        if (!ReadOnlyMethods.Contains(final.Name))
            throw new ArgumentException(
                $"COM method '{final.Name}' is not in the runtime-owned read-only allowlist.",
                nameof(path));

        var args = ParseArguments(argsElement);
        var owned = new HashSet<object>(ReferenceEqualityComparer.Instance);
        try
        {
            var current = Resolve(root, segments, segments.Length - 1, path, owned);
            var result = LateCall(current, final.Name, args);
            var budget = 65536;
            return JsonSerializer.SerializeToElement(ToPlain(result, root, 0, owned, ref budget));
        }
        finally { ReleaseOwned(owned); }
    }

    private static object Resolve(object root, ComAutomationPathSegment[] segments,
        int count, string path, HashSet<object> owned)
    {
        var current = root;
        for (var i = 0; i < count; i++)
        {
            var segment = segments[i];
            current = LateGet(current, segment.Name)
                ?? throw new HostAdapterException("com_null_intermediate",
                    $"COM path '{path}' resolved '{segment.Name}' to null.",
                    retryable: false, ExecutionState.Started);
            Track(current, root, owned);
            if (segment.Index is { } index)
            {
                current = LateCall(current, "Item", [index + 1])
                    ?? throw new HostAdapterException("com_null_indexed_item",
                        $"COM path '{path}' index [{index}] resolved to null.",
                        retryable: false, ExecutionState.Started);
                Track(current, root, owned);
            }
        }
        return current;
    }

    private static object? LateGet(object target, string member)
    {
        try
        {
            if (Getters.TryGetValue(member, out var getter))
                return IllustratorComInterop.RetryRead(() => getter(target));

            getter = BuildGetter(member);
            var result = IllustratorComInterop.RetryRead(() => getter(target));
            // Cache only successful resolutions. Arbitrary invalid caller paths
            // must not permanently retain compiled dynamic call sites.
            lock (GetterCacheGate)
            {
                if (Getters.Count < MaxCachedGetters)
                    Getters.TryAdd(member, getter);
            }
            return result;
        }
        catch (RuntimeBinderException ex)
        {
            throw MemberFailure(member, ex);
        }
    }

    private static object? LateCall(
        object target,
        string member,
        object?[] args)
    {
        try
        {
            var invoker = Invokers.GetOrAdd(
                new CallKey(member, args.Length),
                BuildInvoker);

            return IllustratorComInterop.RetryRead(
                () => invoker(target, args));
        }
        catch (RuntimeBinderException ex)
        {
            throw MemberFailure(member, ex);
        }
    }

    private static Func<object, object?> BuildGetter(string member)
    {
        var target = Expression.Parameter(typeof(object), "target");

        var binder = RuntimeBinder.GetMember(
            CSharpBinderFlags.None,
            member,
            typeof(IllustratorComReadBridge),
            [
                CSharpArgumentInfo.Create(
                    CSharpArgumentInfoFlags.None,
                    name: null)
            ]);

        var body = Expression.Dynamic(
            binder,
            typeof(object),
            target);

        return Expression
            .Lambda<Func<object, object?>>(body, target)
            .Compile();
    }

    private static Func<object, object?[], object?> BuildInvoker(CallKey key)
    {
        var target = Expression.Parameter(typeof(object), "target");
        var args = Expression.Parameter(typeof(object[]), "args");

        var dynamicArguments = new List<Expression>(key.ArgumentCount + 1)
        {
            target
        };

        var argumentInfo = new List<CSharpArgumentInfo>(key.ArgumentCount + 1)
        {
            CSharpArgumentInfo.Create(
                CSharpArgumentInfoFlags.None,
                name: null)
        };

        for (var i = 0; i < key.ArgumentCount; i++)
        {
            dynamicArguments.Add(
                Expression.ArrayIndex(args, Expression.Constant(i)));

            argumentInfo.Add(
                CSharpArgumentInfo.Create(
                    CSharpArgumentInfoFlags.None,
                    name: null));
        }

        var binder = RuntimeBinder.InvokeMember(
            CSharpBinderFlags.None,
            key.Member,
            typeArguments: null,
            typeof(IllustratorComReadBridge),
            argumentInfo);

        var body = Expression.Dynamic(
            binder,
            typeof(object),
            dynamicArguments);

        return Expression
            .Lambda<Func<object, object?[], object?>>(
                body,
                target,
                args)
            .Compile();
    }

    private static object?[] ParseArguments(JsonElement argsElement)
    {
        if (argsElement.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return [];
        if (argsElement.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("'args' must be a JSON array.");

        var count = argsElement.GetArrayLength();
        if (count > IllustratorComMutationBridge.MaxCallArguments)
            throw new ArgumentException("COM read-call argument count exceeds the runtime limit.");

        var result = new object?[count];
        var budget = IllustratorComMutationBridge.MaxArrayElements;
        var i = 0;
        foreach (var arg in argsElement.EnumerateArray())
        {
            if (!IllustratorComMutationBridge.TryConvertValue(
                    arg, $"args[{i}]", 0, ref budget, out result[i], out var error))
                throw new ArgumentException(error!.Message);
            i++;
        }
        return result;
    }

    private static object? ToPlain(
        object? value,
        object root,
        int depth, HashSet<object> owned, ref int budget)
    {
        if (value is double d && !double.IsFinite(d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value is float f && !float.IsFinite(f)) return f.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value is null ||
            value is string ||
            value is bool ||
            value is byte ||
            value is sbyte ||
            value is short ||
            value is ushort ||
            value is int ||
            value is uint ||
            value is long ||
            value is ulong ||
            value is float ||
            value is double ||
            value is decimal)
        {
            return value;
        }

        if (value is DateTime dateTime)
            return dateTime.ToString("O");

        if (value is Array array)
        {
            if (depth >= 16 || array.Length > budget)
                return new Dictionary<string, object?> { ["_comType"] = typeof(Array).FullName, ["_length"] = array.Length, ["_truncated"] = true };
            budget -= array.Length;
            var result = new object?[array.Length];
            var i = 0;
            foreach (var element in array)
                result[i++] = ToPlain(element, root, depth + 1, owned, ref budget);
            return array.Rank == 1 ? result : new Dictionary<string, object?>
            {
                ["_comType"] = typeof(Array).FullName,
                ["_dimensions"] = Enumerable.Range(0, array.Rank).Select(array.GetLength).ToArray(),
                ["_lowerBounds"] = Enumerable.Range(0, array.Rank).Select(array.GetLowerBound).ToArray(),
                ["_length"] = array.Length,
                ["items"] = result
            };
        }

        if (!Marshal.IsComObject(value))
            return Convert.ToString(value);

        if (ReferenceEquals(value, root))
        {
            return new Dictionary<string, object?>
            {
                ["_comType"] = "application",
                ["borrowedRoot"] = true
            };
        }

        Track(value, root, owned);
        if (depth >= 3)
        {
            return new Dictionary<string, object?>
            {
                ["_comType"] = value.GetType().FullName ?? value.GetType().Name
            };
        }

        var summary = new Dictionary<string, object?>
        {
            ["_comType"] = value.GetType().FullName ?? value.GetType().Name
        };

        TryAddPrimitive(summary, value, "Name", "name", root, owned);
        TryAddPrimitive(summary, value, "Count", "count", root, owned);
        TryAddPrimitive(summary, value, "Length", "length", root, owned);
        TryAddPrimitive(summary, value, "Version", "version", root, owned);
        TryAddPrimitive(summary, value, "Uuid", "uuid", root, owned);
        TryAddPrimitive(summary, value, "PageItemType", "pageItemType", root, owned);

        return summary;
    }

    private static void TryAddPrimitive(
        IDictionary<string, object?> summary,
        object target,
        string member,
        string key, object root, HashSet<object> owned)
    {
        try
        {
            var value = LateGet(target, member);

            if (value is null ||
                value is string ||
                value is bool ||
                value is byte ||
                value is sbyte ||
                value is short ||
                value is ushort ||
                value is int ||
                value is uint ||
                value is long ||
                value is ulong ||
                value is float ||
                value is double ||
                value is decimal)
            {
                summary[key] = value switch
                {
                    double d when !double.IsFinite(d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    float f when !float.IsFinite(f) => f.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => value
                };
                return;
            }

            if (value is not null) Track(value, root, owned);
        }
        catch (HostAdapterException ex) when (!ex.Retryable)
        {
            // Common summary properties are opportunistic only.
        }
    }


    private static void Track(object value, object root, HashSet<object> owned)
    {
        if (Marshal.IsComObject(value) && !ReferenceEquals(value, root))
            owned.Add(value);
    }

    private static void ReleaseOwned(HashSet<object> owned)
    {
        foreach (var value in owned)
            IllustratorComInterop.Release(value);
    }

    private static HostAdapterException MemberFailure(
        string member,
        Exception inner) =>
        new(
            "com_member_not_found",
            $"COM member '{member}' could not be resolved: {inner.Message}",
            retryable: false,
            ExecutionState.Started,
            inner.HResult,
            inner);

    private readonly record struct CallKey(
        string Member,
        int ArgumentCount);
}
