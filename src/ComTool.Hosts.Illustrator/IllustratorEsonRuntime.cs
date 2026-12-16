using System.Security.Cryptography;
using System.Text;

namespace ComTool.Hosts.Illustrator;

internal static class IllustratorEsonRuntime
{
    internal const string ResourceName =
        "ComTool.Hosts.Illustrator.Assets.eson-runtime.js";

    internal const string ExpectedSha256 =
        "db0a7b4fd65439c6405a7691524e0188bfd163b2c5a9ebc2b74a48b45a5034a2";

    private static readonly Lazy<string> SourceLazy =
        new(LoadAndVerify, isThreadSafe: true);

    public static string Source => SourceLazy.Value;

    private static string LoadAndVerify()
    {
        var assembly = typeof(IllustratorEsonRuntime).Assembly;

        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded ESON runtime resource '{ResourceName}' was not found.");

        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);

        var source = reader.ReadToEnd();
        var hash = Convert.ToHexString(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(source)))
            .ToLowerInvariant();

        if (!string.Equals(
                hash,
                ExpectedSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Embedded ESON runtime provenance mismatch. Expected {ExpectedSha256}, got {hash}.");
        }

        return source;
    }
}
