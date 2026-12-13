# COMTool Developer Contract

## Purpose
COMTool is the guarded automation runtime for Adobe desktop applications. It provides one execution authority for COM, ExtendScript, plug-in RPC, debugging, workflows, and agent automation using strong target identity (process generation), persistent STA workers, explicit leases, write-ahead mutation state, safe replay for completed mutations, and conservative ambiguity for lost responses after possible dispatch.

## Non-goals
- Second COM implementation (Node SDK is thin client over existing runtime).
- Treating transport success as proof of mutation.
- Silent replay of potentially-dispatched mutations.
- Full Photoshop parity (viability evidence only).
- Same-user process isolation.
- MCP as execution authority (thin adapter only).
- Treating spikes as public API.

## Protocol Version
1.

## Build and Release
- Bootstrap: scripts/dotnet.ps1 --info
- Build/test: scripts/dotnet.ps1 build/test (uses pinned .NET 10.0.401)
- Knowledge: node scripts/build-knowledge-pack.mjs --check
- Node SDK: node --test sdk/node/test/sdk.test.mjs; node sdk/node/test/typecheck.mjs
- Release: scripts/release.ps1 -Version 0.1.2 (runs gates, produces self-contained x64 package/ZIP with manifest)
- Install: powershell -File scripts/install-user.ps1 (side-by-side under current\)
- Dev runtime: scripts/stage-runtime-dev.ps1

## CLI Commands and Flags
ComTool.Cli.exe:
- health [--pipe <name>]
- targets [--pipe <name>]
- status [--target <id>] [--host <host>] [--lease <id>] [--pipe <name>]
- capabilities [--target <id>] [--host <host>] [--lease <id>] [--pipe <name>]
- snapshot [--target <id>] [--host <host>] [--lease <id>] [--pipe <name>]
- get --path <dotted> [--target <id>] [--host <host>] [--lease <id>] [--pipe <name>]
- call-read --path <method> [--args-json <array>] ...
- eval --lease <id> --request-id <id> (--expr <source> | --code <source>) [--effects <class>] [--timeout-ms <100-3600000>] [--retry-budget-ms <0-3600000>] [--pipe <name>]
- run-file --lease <id> --request-id <id> --path <jsx> --sha256 <hash> ...
- reconcile --lease <id>
- lease-acquire/renew/release [--target <id>] [--host <host>] [--ttl-ms <ms>]
- incident-resolve / mutation-reconcile / artifact-describe / artifact-read / stdio [--no-self-heal]
- --help / --version

RuntimeHost.exe [--stdio] [--pipe <name>] [--state-dir <path>] [--host illustrator ...]

Mcp.exe --server [--pipe <name>] or --self-test

comtool-v2-run run/test/eval/test-eval with matching flags.

## Operation Names
**Core/runtime:**
core.runtime.health, core.operations.list, core.operation.describe, core.operation.examples, core.incidents.list, core.incident.resolve, core.targets.list, core.target.capabilities, core.target.status, core.target.snapshot, core.target.reconcile, core.target.host.terminate, core.target.lease.acquire, core.target.lease.renew, core.target.lease.release, core.artifact.describe, core.artifact.read, core.workflow.submit, core.workflow.get, core.workflow.cancel, core.workflow.resume

**Knowledge:**
knowledge.describe, knowledge.search, knowledge.symbol, knowledge.enum, knowledge.paths

**COM/ExtendScript:**
com.get, com.call.read, com.set, com.call, script.eval, script.runFile, script.validate, script.codec.status

**Illustrator:**
illustrator.document.read, illustrator.document.create, illustrator.document.open, illustrator.document.save, illustrator.document.saveAs, illustrator.document.close, illustrator.artboard.read, illustrator.artboard.setName, illustrator.artboard.setRect, illustrator.layer.read, illustrator.layer.setName, illustrator.layer.setVisible, illustrator.layer.setLocked, illustrator.layer.setOpacity, illustrator.action.run, illustrator.menu.execute

**Debug/Plugin:**
debug.session.open, debug.session.status, debug.session.command, debug.session.close, plugin.message, plugin.debug.diagnostics, plugin.debug.control

**Watch/Condition:**
watch.condition

## Request / Error Shapes
OperationRequest: {protocolVersion:1, id (1-128 chars), operation (1-256 chars), input, target?, policy?, preconditions?, postconditions?}

OperationResult: {protocolVersion:1, id, operation, ok, status (enum: completed/invalid_request/...), targetState (enum), result?, error?, evidence?, timing?}

ProtocolError: {kind (open string 1-128 chars), message, retryable, execution (enum: not_started/...), hResult?, suggestedActions? (≤16)}

ProtocolValue: {kind (enum: null/string/number/boolean/array/object), value?}

## Limits
- Control frame: 1 MiB default
- Artifact: 64 MiB ceiling, 32 KiB offload threshold
- Concurrent NDJSON: 32
- Worker watchdog: 100 ms – 3,600,000 ms
- Retry budget: 0 – 3,600,000 ms default 2,000
- Workflow steps: 64
- Preconditions/postconditions: 128 max, 1M chars
- Request ID: 128 chars max; operation name 256 chars
- Knowledge query limits, poll intervals, and termination waits are also bounded.

## Unreleased changes

`resultMode` (`value`, `discard`, or `legacy`), a `selfHeal` default of true, and a `statements` alias are in progress and are not part of the released contract.