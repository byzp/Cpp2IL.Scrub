# Cpp2IL.Scrub

A C# post-processing component for Cpp2IL. A shared cleanup engine powers a standalone CLI and a Cpp2IL plugin while preserving generated project layouts, including `CSharp/`, `References/`, project files, and relative references.

Requires the .NET 10 SDK. Project, assembly, and directory names follow the Cpp2IL `Cpp2IL.*` / `Cpp2IL.Plugin.*` conventions. Analysis uses loaded runtime metadata and supports self-contained single-file hosts.

## Command line

The CLI builds independently of Cpp2IL:

```bash
dotnet build Cpp2IL.Scrub/Cpp2IL.Scrub.csproj -c Release
dotnet run --project Cpp2IL.Scrub -c Release -- --project /path/to/output --output /path/to/clean-output
```

Input can be an output root, a C# project directory, or a `.csproj`, `.sln`, `.slnx`, or `.proj` file. Use the output root containing `CSharp` and `References` to copy the complete project. File inputs process their containing directory and its descendants; solution references to other directories are not followed.

The default destination is `<input-directory>.Scrub`. It must be new or empty and must not overlap the input tree. Non-C# files are copied byte for byte; build and tool directories such as `bin`, `obj`, and `.git` are excluded. Symbolic links are rejected. In-place processing replaces only changed C# files through temporary files and preserves encoding, BOM, line endings, and existing Unix file permissions.

```bash
# Analyze without writing a project or default report.
dotnet run --project Cpp2IL.Scrub -- --project /path/to/output --dry-run

# Check whether cleanup is needed, for example in CI.
dotnet run --project Cpp2IL.Scrub -- --project /path/to/output --check

# Explicitly process the input in place.
dotnet run --project Cpp2IL.Scrub -- --project /path/to/output --in-place

# A dry run can write a new JSON report when explicitly requested.
dotnet run --project Cpp2IL.Scrub -- --project /path/to/output --dry-run --report /path/to/new-report.json
```

`--jobs 1..32` controls file concurrency; the default is at most four workers. Individual stages can be disabled with `--no-rename`, `--no-expressions`, `--no-control-flow`, `--no-type-names`, `--no-runtime`, `--no-constructors`, and `--no-format`. Use `--help` for all options. Exit codes are `0` for success, `1` when a check finds changes, `2` for argument or I/O errors, and `130` for cancellation.

Normal runs write `scrub-report.json` in the output root. It contains scanned, changed, and skipped counts, rule counts, and entries for changed or skipped files. Reports contain no source text.

## Plugin and joint builds

By default, the plugin references the adjacent `../Cpp2IL` checkout. A different checkout can be selected explicitly:

```bash
dotnet build Cpp2IL.Scrub.slnx -c Release -p:Cpp2IlSourceRoot=/path/to/Cpp2IL
```

`Cpp2IL.Plugin.Scrub` uses actual `ProjectReference` entries to build Cpp2IL.Core and its dependencies together. No Cpp2IL source or solution changes are required. Adding `Cpp2IL.Plugin.Scrub/Cpp2IL.Plugin.Scrub.csproj` to another solution uses the same reference graph. Source builds create the usual `bin` and `obj` directories in the selected checkout. Use an isolated copy when that checkout is shared, or reference matching existing assemblies:

```bash
dotnet build Cpp2IL.Scrub.slnx -c Release -p:Cpp2IlBinaryRoot=/path/to/Cpp2IL.Core/bin/Release/net10.0
```

The binary directory must contain matching `Cpp2IL.Core.dll` and `LibCpp2IL.dll` assemblies. Build the plugin against the Cpp2IL version that will load it. The integration requires the `CsRecoveryOutputFormat` API.

Copy the plugin DLL, `Cpp2IL.Scrub.Core.dll`, and dependency DLLs from `Cpp2IL.Plugin.Scrub/bin/Release/net10.0/` into `Plugins/` under the Cpp2IL working directory. Keep the host's own Cpp2IL.Core and LibCpp2IL assemblies; the plugin build does not copy these two host assemblies.

The plugin registers two output formats through `RegisterCpp2IlPlugin`:

- `cs-recovery-scrub` exports recovered C# and then cleans the completed project in place.
- `scrub` cleans an existing `CSharp` project under the output root, including projects created by another completed exporter.

```bash
./Cpp2IL <host-options> --output-as cs-recovery-scrub
```

Cpp2IL currently defers ordinary `cs-recovery` exports until after its output loop and plugin completion callbacks. Select `cs-recovery-scrub` for combined recovery and cleanup. Combining `cs-recovery scrub` cannot wait for the deferred export. Recovery errors propagate before cleanup starts.

An embedding host can call the component after its own export finishes:

```csharp
using Cpp2IL.Plugin.Scrub;
var report = ScrubComponent.Process(outputRoot);
```

Hosts without Cpp2IL dependencies can use `Cpp2IL.Scrub.Core.ProjectScrubber`, or `SourceScrubber.Scrub` for individual C# texts. Both accept cancellation tokens.

## Semantic cleanup

- Rename bound `__cpp2ilLocalN` locals to readable names without collisions. Preserve fields, parameters, literal contents, and local names that affect `nameof`.
- Remove adjacent, single-use intermediate locals when their types and evaluation order are known. Forward pure initializers into compound return expressions, including built-in numeric conversions, while preserving checked conversion behavior.
- Simplify built-in boolean comparisons, conditional expressions, double negation, and proven integer 0/1 boolean encodings. Preserve user operators, dynamic expressions, nullable semantics, and unknown types.
- Remove jumps to the next label and labels with no jump references. Preserve loop targets and `goto case`.
- Replace bound primitive type names with C# keywords while retaining other qualified names.
- Coalesce consecutive framework `Thread.MemoryBarrier()` calls when no intervening operation or attached comment requires preservation.
- Remove a framework `RunClassConstructor(typeof(Self).TypeHandle)` call only inside that type's executing static constructor.
- Recover `GetUninitializedObject(typeof(T))` followed by a built-in null guard and the unresolved generated `_002Ector(...)` spelling as `new T(...)` when an accessible matching constructor can be bound. Preserve branch scopes, fallback branches, and fences around constructor execution. Reject ordinary resolved methods, unknown types, inaccessible constructors, overloaded null comparisons, comments that would move, and arguments with effects or unsupported conversions.
- Recover complete constructor chains of parameterless `new T()`, built-in non-null checks, and assignments to the containing type's instance fields as direct field initializers in the constructor body. Preserve allocation order and constructor exceptions; exclude properties, extra local uses, comments, unknown types, and additional business operations.
- Normalize indentation to four spaces while preserving comments, diagnostic notes, and literal contents.

### Constructor source recovery

A generated constructor that allocates several collections through nested null guards can become:

```csharp
public Example()
{
    first_ = new Collection<First>();
    second_ = new Collection<Second>();
}
```

This rule recognizes the entire initialization chain before changing it. Successful object creation cannot return null, so its built-in null checks and final allocation-failure throw are redundant. Each intermediate local must be used only by its null check and field assignment.

For these complete chains, a proven Cpp2IL native metadata publication prefix is treated as source-recovery scaffolding and removed. This intentionally discards observations of the generated native byte flag and its publication fences. Ordinary methods keep the publication behavior described below. Use `--no-constructors` to retain that behavior in constructor chains as well.

Previously scrubbed publication prefixes are also recognized when their private generated helper still has exactly the expected fence-and-write implementation. Modified helpers are preserved.

An immediately preceding `RunClassConstructor(typeof(T).TypeHandle)` is removed only when it names the allocated type and that type has no static initializer or its initialization is guaranteed by `new`. Generated source declarations take precedence over reference metadata for this check. Calls with uncertain `beforefieldinit` timing remain in their original position. The containing type's own static constructor and initialization timing are unchanged.

Project references are used only for the constructor recovery model, so collection types declared in another generated assembly can be bound without broadening the other cleanup passes.

### Metadata publication and static constructors

Native metadata initialization flags can be shared across methods and types, or reset after publication. Moving an entire guard into the containing business type's static constructor would change initialization timing and repeated-call behavior.

For a proven generated publication block containing only consecutive framework barriers followed by `Flag = 1`, Scrub introduces a private nested helper with a static constructor. The original guard remains in place. The helper retains a fence and flag write on every publication call; its constructor provides the additional first-use fence. The containing type keeps its original static constructor and `beforefieldinit` behavior.

Flag ownership must be proven by a complete generated declaration in the processed source tree or field metadata from `Cpp2IL.NativeState`. Source declarations take precedence over reference metadata. Volatile, readonly, and constant flags, containers with constructors, partial containers, and guards with additional operations are excluded. Project processing checks source and reference declarations for framework type shadows before applying runtime rewrites. Use `--no-runtime` to disable these transformations.

### Analysis boundaries

Structural passes run to a fixed point and rebuild semantic binding after changes. Source with syntax errors or preprocessor directives is preserved and reported as skipped. Cleanup preserves comments and literal contents and does not reconstruct missing business logic. Unproven runtime scaffolding, pointer operations, and exceptions remain in place.

Analysis uses per-file compilation with loaded framework metadata. Project processing also examines declarations and nearby `References/*.dll` files for runtime shadowing and generated flag ownership. Constructor recovery additionally binds against non-framework project references and checks matching generated type declarations; it does not compile the full project reference graph. Compile generated projects with their actual references for complete validation.

## Validation

```bash
dotnet run --project Cpp2IL.Scrub.Tests -c Release -p:Cpp2IlBinaryRoot=/path/to/matching/assemblies
```

The test executable exits with a nonzero code on failure. It compiles and executes before/after samples to compare behavior and checks recovered constructors, publication resets and concurrency, static initialization timing, runtime type shadows, checked conversions, evaluation order, closures, operators, NaN, control flow, naming collisions, encodings, project copying, idempotence, CLI exit codes, and actual Cpp2IL plugin registration.

A complete project copy can also be checked for idempotence, syntax, string and comment preservation, and unchanged non-source bytes:

```bash
dotnet run --project Cpp2IL.Scrub.Tests -c Release -p:Cpp2IlBinaryRoot=/path/to/matching/assemblies -- --validate-corpus /path/to/original /path/to/clean-output
```
