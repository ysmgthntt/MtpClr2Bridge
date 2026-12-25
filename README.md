# MtpClr2Bridge

**MtpClr2Bridge** connects Microsoft.Testing.Platform (MTP) to test frameworks that run on CLR 2.0. You can discover and run tests from `dotnet test` or Visual Studio Test Explorer while keeping your test project on .NET Framework 3.5.

Each bridge targets a specific test framework. The only bridge currently available is **MtpClr2Bridge.XunitV1** for xUnit 1.9.2.

## MtpClr2Bridge.XunitV1

### Architecture

```text
dotnet test / Visual Studio Test Explorer (MTP)
  -> MtpClr2Bridge.XunitV1.Host (net48, ITestFramework)
       --[Named Pipe IPC]-->
         MtpClr2Bridge.XunitV1.Worker (net35, x86 / x64, CLR 2.0)
           -> xunit.runner.utility.dll (1.9.2)
             -> Your net35 test assembly
```

- **Host (`net48`)**: Runs Microsoft.Testing.Platform on .NET Framework 4.8.
- **Worker (`net35`, `x86` & `x64`)**: Runs xUnit tests on CLR 2.0 (`<supportedRuntime version="v2.0.50727" />`). Architecture is automatically selected from `PlatformTarget` / PE header (`x86` or `x64`).
- **NuGet Packaging**: Ships binaries under `tools/` and MSBuild wiring under `buildTransitive/` (no `lib/` reference assemblies), allowing `net35` projects to reference it via standard `PackageReference`.
- **Supported Runners**:
  - **`dotnet test`** (AnyCPU, `x86`, and `x64`, including `--list-tests`, `--filter-uid`, `--filter-class`, and `--filter-method`).
  - **Visual Studio Test Explorer** via an auto-generated C# 3.0 `OutputType=Exe` bootstrap entry point that forwards MTP arguments to the `net48` host.

### Prerequisites

- Windows with .NET Framework 3.5 (CLR 2.0) and .NET Framework 4.8 installed.
- For `dotnet test`, a .NET SDK that supports the Microsoft.Testing.Platform runner.

### Getting started

1. Enable Microsoft.Testing.Platform runner in `global.json`:

```json
{
  "test": {
    "runner": "Microsoft.Testing.Platform"
  }
}
```

2. Reference `xunit` (1.9.2) and `MtpClr2Bridge.XunitV1` in your `net35` test project:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net35</TargetFramework>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="xunit" Version="1.9.2" />
    <PackageReference Include="MtpClr2Bridge.XunitV1" Version="0.1.0" />
  </ItemGroup>
</Project>
```

3. Run tests from CLI or Visual Studio Test Explorer:

```powershell
dotnet test --project path/to/YourTests.csproj
dotnet test --project path/to/YourTests.csproj --list-tests
dotnet test --project path/to/YourTests.csproj -p:Platform=x86
dotnet test --project path/to/YourTests.csproj -p:Platform=x64
```

### Filtering by class or method

Filters match the entire fully qualified name, ignoring case. Use `*` to match zero or more characters, including dots. All other characters, including `?`, are literal. Multiple names after one option match any of those names. When combining options, a test must match all filters. Selecting a theory runs all its data rows.

```powershell
dotnet test --project path/to/YourTests.csproj -- --filter-class Example.MathTests
dotnet test --project path/to/YourTests.csproj -- --filter-method Example.MathTests.Add Example.MathTests.Subtract
dotnet test --project path/to/YourTests.csproj --list-tests -- --filter-class Example.MathTests Example.TextTests
dotnet test --project path/to/YourTests.csproj -- --filter-class "*MathTests"
dotnet test --project path/to/YourTests.csproj -- --filter-method "*.Add"
```

### Debugging tests

Use **Debug Tests** in Visual Studio to hit breakpoints in test methods. When the debugger is attached at startup, the generated CLR 2.0 test executable runs the worker in its own process. For AnyCPU projects, tests use the bitness of the process Visual Studio launches.

Ordinary runs and `dotnet test` use a separate worker process. To exercise the in-process path without a debugger, set `CLR2_BRIDGE_INPROC_WORKER=1` and launch the test executable directly.

## Roadmap

See [docs/roadmap.md](docs/roadmap.md) for deferred features such as bundled MTP extensions (e.g., TRX reporting), CLI debugger attachment, and remaining IDE verification.

## License

This project is licensed under the MIT License. See [LICENSE](LICENSE) for details. The licenses of the libraries bundled in the NuGet package are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
