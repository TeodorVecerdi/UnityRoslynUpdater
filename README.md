# Unity Roslyn Updater
A tool to update the Roslyn compiler and C# language versions for a Unity installation.

# Installation
**NOTE**: This will modify your Unity installation folder, administrative privileges are required!

## Interactive Mode
Launch the tool directly to interactively select a Unity editor version to patch.

## Command Line (Advanced) Mode
Pass the Unity editor path to `UnityRoslynUpdater.exe`:

`UnityRoslynUpdater.exe <path to Unity Editor folder>`

For example: `UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\2022.3.8f1\Editor"`

## Selecting Operations
By default, every operation that applies to the editor is applied. Use `--only` or `--skip` with a comma-separated list of operation names to change that (the editor path can be omitted to select it interactively):

Operation | Description
-|-
`sdk` | Links the editor to the newest .NET SDK installed on the machine (or the one selected with `--sdk`). Unity 6 and earlier only.
`compiler` | Links only the editor's C# compiler, and the MSBuild task that runs it, to those of the newest .NET SDK installed on the machine (or the one selected with `--sdk`). Unity 7 and later only, see [Unity 7](#unity-7).
`source-generator` | Patches Unity's source generator so scripts using file-scoped namespaces are mapped to their classes.
`assemblies` | Patches Unity assemblies for compatibility with newer C# versions. Unity 6 and earlier only.
`docs` | Downloads missing BCL documentation for IntelliSense.
`msbuild` | Patches the MSBuild SDKs of Unity's MSBuild compilation mode: .NET and the latest C# version as defaults (Unity 7 up to 7000.0.0a22), and fixes for stale builds and repeated imports. Unity 6.7 and later, and only applied when asked for with `--only`, see [MSBuild Compilation Mode](#msbuild-compilation-mode).

For example, to only fix file-scoped namespace support on an editor that already ships a recent enough compiler:

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\7000.0.0a7\Editor" --only source-generator`

Asking for an operation that doesn't apply to the editor (such as `--only sdk` for Unity 7) is an error.

`--restore` undoes the `compiler` and `msbuild` operations instead of applying them (both, or the ones selected with `--only`), which puts back what Unity shipped with:

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\7000.0.0a22\Editor" --restore`

## Selecting an SDK
By default, the editor is linked to the newest .NET SDK installed on the machine, including prereleases. Use `--sdk` with a full version or a prefix of one to pick a specific SDK instead (the newest match is used):

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\6000.7.0b3\Editor" --sdk 10.0`

The selected SDK stays in use until the tool is run again, even if newer SDKs are installed. Without `--sdk`, Unity 6.5+ editors linked with the `sdk` operation always use the newest installed SDK.

# Usage
After updating the Roslyn compiler, newer C# language versions are available but not enabled by default. To enable them, you must explicitly opt in for each assembly definition in your project.

Create a `csc.rsp` file in the same directory as your assembly definition (`.asmdef`) file with the following content (replace `14` with your desired language version):
```
-langversion:14
```

**NOTE**: Version 2.0.24 or later of the `com.unity.ide.visualstudio` package is required for the language version specified in `csc.rsp` to be reflected in the generated `.csproj` files.

Unity 7 doesn't need this: it compiles every assembly with the latest language version of its compiler.

# Unity 7
Unity 7 runs on .NET and ships with its own .NET SDK, which it uses for more than compiling scripts: its build tools (Bee, the IL post-processor runner, Burst, the API updater) run on that SDK's runtime, and scripts are compiled against its reference assemblies. Linking the whole SDK to the one installed on the machine would replace all of that, so the `sdk` operation is refused for these editors. The `compiler` operation is applied instead, which only replaces the C# compiler:

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\7000.0.0a22\Editor"`

* `Editor\Data\DotNetSdk\sdk\<version>\Roslyn` is linked to the same directory of the selected SDK. It holds the compiler (`bincore`) and the MSBuild task that runs it. The directory Unity shipped with is moved to `Editor\Data\BuiltInDotNetSdk`.
* When Unity's MSBuild can't run the MSBuild task of the selected SDK, only `Roslyn\bincore` is linked, and the tool says so. Scripts compile as usual, but not in Unity's [MSBuild compilation mode](#msbuild-compilation-mode).
* A compiler only starts on the .NET runtime of the SDK it comes from, or a later one, and Unity starts it with its own `dotnet.exe`. When Unity's runtime is too old for the compiler, the runtime it needs is linked into `Editor\Data\DotNetSdk\shared\Microsoft.NETCore.App`, next to Unity's.
* Unity's own tools keep running on the runtime Unity shipped with. To guarantee that, a runtime is only linked when its major or minor version is newer than Unity's: a newer patch of the same version would be picked up by every tool. Unity 7000.0 ships with .NET 10.0, so the .NET 11 runtime has to be installed, also when selecting a newer .NET 10 SDK with `--sdk`.

Close the editor before running the tool, and run it again after updating or removing the .NET SDK or runtime it linked to. The selected SDK stays in use until then. If the tool can't move the directory, a compiler server (`VBCSCompiler`) or MSBuild node (`dotnet`) that the editor left behind is still running.

Unity doesn't notice that its compiler changed. Scripts that were already compiled are not compiled again until they change, and assemblies of packages are also restored from Unity's shared compile caches. To have everything compiled by the new compiler, delete the `Library\Bee` and `Library\MSBuild` directories of the project, and `%LOCALAPPDATA%\Unity\Caches\bee` and `%LOCALAPPDATA%\Unity\Caches\msbuild`.

## Using C# 15
Since Unity 7 compiles with `-langversion:latest`, linking the compiler of the .NET 11 SDK makes C# 15 the language version of every assembly, including Unity's packages. No `csc.rsp` is needed.

The compiler of a .NET 10 SDK keeps `latest` at C# 14. The one of .NET SDK 10.0.403 (Roslyn 5.9) does know the C# 15 features (unions, closed hierarchies, extension indexers, labeled `break` and `continue`), as preview features: enable them per assembly with `-langversion:preview` in `csc.rsp`. This also enables whatever else is in preview in that compiler, such as pointer declarations and `fixed` outside an unsafe context.

Some C# 15 features need types that .NET 10 doesn't have. Until they are available, declare them in your own code:

Feature | Types
-|-
Union types | `System.Runtime.CompilerServices.UnionAttribute`, `System.Runtime.CompilerServices.IUnion`
Closed hierarchies | `System.Runtime.CompilerServices.IsClosedTypeAttribute`

## MSBuild Compilation Mode
In Unity's experimental MSBuild compilation mode, scripts are compiled by the compiler's MSBuild task, running in the MSBuild of Unity's own SDK. Task and compiler have to be of the same version: the compiler server rejects any other task, which fails the build with `server reports different hash version than build task`. So this mode only works when the tool could link the task as well.

Unity 7000.0 ships with .NET SDK 10.0.303 (MSBuild 18.6). The MSBuild task of the .NET 11 SDK needs a newer MSBuild (it runs in the 18.9 of .NET SDK 10.0.403), so it can't be linked. Select a .NET 10 SDK instead, whose C# 15 support is described above:

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\7000.0.0a22\Editor" --sdk 10`

### Compiling Against .NET
From 7000.0.0a23, where MSBuild is the default compilation for scripts, the SDKs take the target framework and the C# version from the API compatibility level of the project themselves, and the `msbuild` operation leaves them alone. It still applies the fixes described in the sections below.

Up to 7000.0.0a22, this mode compiles every project against .NET Standard 2.1 and with C# 9, whatever the API compatibility level of the project is: packages are pinned to .NET Standard 2.1, and the `ProjectSettings\enablelastdotnet.config` switch for the other projects has no effect. Scripts and packages that need .NET 10 or a newer C# version don't compile. On those versions the `msbuild` operation changes these defaults to the .NET version of the editor (`net10.0`) and to `latest`, which is how the default pipeline compiles a project with the .NET API compatibility level. A project that sets `TargetFramework` or `LangVersion` itself keeps its own.

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\7000.0.0a22\Editor" --only compiler,msbuild --sdk 10`

The defaults are those of the MSBuild SDKs `Unity.Sdk` and `Unity.EntryPoint.Sdk`, which Unity ships as NuGet packages in `Editor\Data\MSBuild\sdk-nugets`. The operation doesn't change these packages. It adds patched copies with a higher version next to them (`1.0.128.959536204` next to `1.0.128`), because NuGet extracts a version of a package only once into its global packages folder, and would keep using a copy of the original that it extracted earlier. Unity pins the highest version it finds in the `global.json` of a project the next time it compiles, so that file changes along with the editor. The version is derived from the patched content: the same packages patched by the same version of this tool get the same version on every machine.

### Changes to UnityProject.Build.props
Unity only builds a project whose inputs are newer than its outputs, and `UnityProject.Build.props` and `UnityProject.Build.targets`, which configure every project that isn't in a package, are not among those inputs. After a change to one of them nothing is built, and a project that is built for another reason gets the new settings while the others keep the old ones, until the editor is restarted. The `msbuild` operation makes the two files inputs of every project that imports them, so a change rebuilds those projects with the next compilation.

The files that the editor generates for every project (`Library/MSBuild/UnityProps/Common/*.props`: the scripting defines, the references, the analyzers) have the same problem. Switching to a build profile with other scripting defines, for example, starts a compilation that still uses the earlier defines, and only a restart of the editor applies the new ones. The operation makes those files inputs of every project as well. The editor only writes one of them when its content changes, so nothing more is built otherwise.

MSBuild evaluates a project again only when a file that it imports has changed. A condition that depends on something else, such as `Exists('some file')`, keeps its earlier result. With the operation applied, saving `UnityProject.Build.props` again is enough to have such conditions read anew.

### Opening the Project in an IDE
`Unity.Sdk` loads its build tasks from a folder named after the .NET version that MSBuild runs on, and ships that folder only for the .NET of the editor. An IDE that loads the projects with a newer .NET SDK (the `global.json` that Unity writes allows it) reports `MSB4062: The "ILPostProcessingTask" task could not be loaded` for every project with an IL post processor. The patched SDK falls back to the folder that exists.

### Unity 6.7
Unity 6.7 has the MSBuild compilation mode as well (`-enable-msbuild`), with older SDKs. The operation doesn't change what its projects target: scripts run on Mono there, and keep compiling against .NET Standard 2.1. It applies the change above and two more.

`Unity.Sdk` 1.0.80 imports `UnityProject.Build.props` but not `UnityProject.Build.targets`. The patched SDK imports it where the SDKs of Unity 7 do: after the content of the project and the files that Unity generates for it, and before `UpmProjectReference` items become project references. That is the place to change what an assembly definition's project references, for example to point the reference that an assembly definition has to a hand-written project at that project:

```xml
<UpmProjectReference Update="MyGame.Database.gen.csproj">
  <_HintPath>$(SolutionDir)Assets/Scripts/MyGame.Database/MyGame.Database.csproj</_HintPath>
</UpmProjectReference>
```

`Unity.Sdk` 1.0.80 also imports the files that Unity generates for all projects into every project. Each of them hands the settings of an assembly definition (its analyzers, rule sets and additional files) to the projects that reference it, so every project gets those of every assembly, and each build reports the repeated imports with thousands of `MSB4011` warnings. The patched SDK imports the file of the project itself, as the SDKs of Unity 7 do.

`UnityRoslynUpdater.exe "C:\Program Files\Unity\Hub\Editor\6000.7.0b11\Editor" --only msbuild`

Warnings of earlier builds are replayed for projects that are not built again. After applying the operation, close the editor and delete `Library\MSBuild\ProjectCache\Debug.unity.build.cache` and `Debug.unity.buildresult.cache` of the project.

# Language Support
* Working
  * Feature works exactly as expected.
* PolySharp
  * Feature works when using [PolySharp](https://github.com/Sergio0694/PolySharp) and/or manually implementing missing APIs.
* Not Supported
  * Requires runtime features or BCL changes that Unity does not have. Attempting to use the feature may result in compiler errors.
* Crash
  * Requires runtime features that Unity does not have. Attempting to use the feature may compile, but will result in crashes.

## C# 15
Feature | Status
-|-
[Collection expression arguments](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#collection-expression-arguments) | Working
[Union types](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#union-types) | PolySharp
[Closed hierarchies](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#closed-hierarchies) | PolySharp
[Extension indexers](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#extension-indexers) | Working
[Labeled break and continue](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#labeled-break-and-continue) | Working
[Non-virtual static interface members on older runtimes](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#non-virtual-static-interface-members-on-older-runtimes) | Working
[Memory safety](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15#memory-safety) | Working

Union types and closed hierarchies need the types listed under [Using C# 15](#using-c-15), which you declare yourself.

Memory safety: the pointer relaxations and the `unsafe(...)` expression work with the preview language version. The updated rules, where an `unsafe` member has to be used from an unsafe context, are a separate opt-in: `-features:updated-memory-safety-rules` in `csc.rsp`. The compiler embeds `MemorySafetyRulesAttribute` itself, so no type has to be declared. In Unity 6.7 an assembly can't be compiled with them, though: the code that Unity's serialization source generator adds to the assembly calls one of its own `unsafe` methods from a safe context (CS9362).


## C# 14
Feature | Status
-|-
[Extension members](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#extension-members) | Working
[Null-conditional assignment](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#null-conditional-assignment) | Working
[`nameof` supports unbound generic types](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#unbound-generic-types-and-nameof) | Working
[More implicit conversions for `Span<T>` and `ReadOnlySpan<T>`](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#implicit-span-conversions) | Working
[Modifiers on simple lambda parameters](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#simple-lambda-parameters-with-modifiers) | Working
[`field` backed properties](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#the-field-keyword) | Working
[`partial` events and constructors](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-14#more-partial-members) | Working

## C# 13
Feature | Status
-|-
[`params` collections](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#params-collections) | Working
[New lock type and semantics](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#new-lock-object) | Not Supported
[New escape sequence - \\e](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#new-escape-sequence) | Working
[Method group natural type improvements](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#method-group-natural-type) | Working
[Implicit indexer access in object initializers](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#implicit-index-access) | Working
[Enable `ref` locals and `unsafe` contexts in iterators and `async` methods](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#ref-and-unsafe-in-iterators-and-async-methods) | Working
[Enable `ref struct` types to implement interfaces](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#ref-struct-interfaces) | Not Supported
[Allow `ref struct` types as arguments for type parameters in generics](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#allows-ref-struct) | Not Supported
[Partial properties and indexers](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#more-partial-members) | Working
[Overload resolution priority](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#overload-resolution-priority) | PolySharp
[`field` backed properties](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-13#the-field-keyword) | Working

## C# 12
Feature | Status
-|-
[Primary constructors](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-12#primary-constructors) | Working
[Optional parameters in lambda expressions](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-12#default-lambda-parameters) | Working
[Alias any type](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-12#alias-any-type) | Working
[Inline arrays](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-12#inline-arrays) | Not Supported
[Collection expressions](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-12#collection-expressions) | Working
[Interceptors](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-12#interceptors) | Working<sup>1</sup>

1. Unity does not use MSBuild, so the `InterceptorsNamespaces` property that normally enables interceptors has no effect. Instead, add the namespaces of the generated interceptors to `csc.rsp` (separated by `;`), e.g. `-features:InterceptorsNamespaces=Dapper.AOT`, otherwise the generated code fails to compile with CS9137.

## C# 11
Feature | Status
-|-
[Raw string literals](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#raw-string-literals) | Working
[`static abstract`/`static virtual` members in interfaces](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#generic-math-support) | Not Supported
[Checked user defined operators](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#generic-math-support) | Working
[Relaxed shift operators](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#generic-math-support) | Working
[Unsigned right-shift operator](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#generic-math-support) | Working
[Generic attributes](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#generic-attributes) | Crash
[UTF-8 string literals](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#utf-8-string-literals) | Working
[Newlines in string interpolations](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#newlines-in-string-interpolations) | Working
[List patterns](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#list-patterns) | Working
[File-local types](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#file-local-types) | Working
[Required members](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#required-members) | PolySharp
[Auto-default structs](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#auto-default-struct) | Working
[Pattern match `Span<char>` or `ReadOnlySpan<char>` on a constant `string`](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#pattern-match-spanchar-or-readonlyspanchar-on-a-constant-string) | Working
[Extended nameof scope](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#extended-nameof-scope) | Working
[Numeric `IntPtr` and `UIntPtr`](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#numeric-intptr-and-uintptr) | Working
[`ref` fields](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#ref-fields-and-ref-scoped-variables) | Not Supported
[`ref scoped` variables](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#ref-fields-and-ref-scoped-variables) | PolySharp
[Improved method group conversion to delegate](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-11#improved-method-group-conversion-to-delegate) | Working

## C# 10
Feature | Status
-|-
[Record structs](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#record-structs) | Working
[Improvements of structure types](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#improvements-of-structure-types) | Working
[Interpolated string handler](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#interpolated-string-handler) | PolySharp
[Global using directives](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#global-using-directives) | Working
[File-scoped namespace declaration](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#file-scoped-namespace-declaration) | Working<sup>1</sup>
[Extended property patterns](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#extended-property-patterns) | Working
[Lambda expression improvements](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#lambda-expression-improvements) | Working
[Constant interpolated strings](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#constant-interpolated-strings) | Working
[Record types can seal ToString](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#record-types-can-seal-tostring) | Working
[Assignment and declaration in same deconstruction](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#assignment-and-declaration-in-same-deconstruction) | Working
[Improved definite assignment](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#improved-definite-assignment) | Working
[Allow AsyncMethodBuilder attribute on methods](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#allow-asyncmethodbuilder-attribute-on-methods) | Not Supported<sup>2</sup>
[CallerArgumentExpression attribute](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#callerargumentexpression-attribute-diagnostics) | PolySharp
[Enhanced #line pragma](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-10#enhanced-line-pragma) | Working

1. Unity 2021 and earlier require [UnityNamespacePatch](https://github.com/DaZombieKiller/UnityNamespacePatch) to be installed.
2. `AsyncMethodBuilderAttribute` requires changes to its `[AttributeUsage]` attribute for this to work.
