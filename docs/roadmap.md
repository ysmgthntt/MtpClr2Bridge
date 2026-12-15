# Roadmap / Future Work

This document tracks features intentionally deferred from the initial MVP of **MtpClr2Bridge.XunitV1**.

## Deferred Items

### 1. Bundled Microsoft.Testing.Platform Extensions (e.g., TRX Report, Code Coverage)
- **Background**: Because `net35` test projects cannot directly reference `net462+` MTP extension NuGet packages (such as `Microsoft.Testing.Extensions.TrxReport`), extensions must either be bundled into the `net48` MTP host or loaded via a dedicated host extension mechanism.
- **Future Work**:
  - Evaluate bundling `Microsoft.Testing.Extensions.TrxReport` into `MtpClr2Bridge.XunitV1.Host` so `--report-trx` works out of the box in CI environments.
  - Explore an opt-in mechanism for loading additional MTP extensions on the host side.

### 2. Interactive Test Debugging Support
- **Implemented** — Visual Studio **Debug Tests** runs tests inside the generated CLR 2.0 executable when a debugger is attached at startup.
- **Future work** — Verify breakpoint behavior in VS Code C# Dev Kit and evaluate an option for CLI workers to wait for a debugger.

### 3. Visual Studio Test Explorer & VS Code (C# Dev Kit) Full Verification
- **Background**: `OutputType=Exe` with an auto-generated C# 3.0 `Main` bootstrap enables IDE runners to launch `TargetPath` (`.exe`) directly instead of failing with `dotnet exec` on a `net35` `.dll`. Live end-to-end verification in **Visual Studio Test Explorer** (discovery and execution) has been verified and passed on a real `net35` project.
- **Future Work**:
  - Perform live end-to-end verification in **VS Code C# Dev Kit** (discovery, execution, filtering, and `--server` communication).
  - Handle any remaining IDE-specific edge cases.

### 4. Additional xUnit 1.x Features & Optimization
- Parallel assembly/fixture execution control if needed.
- Support for xUnit 1.x traits (`[Trait]`) filtering and metadata mapping to MTP `TestMetadataProperty`.
- Reusing a single CLR 2.0 worker process across discovery + execution within a test session if beneficial.
