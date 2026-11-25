---
name: csharp-15
description: Work on C# 15 code using the .NET 11 SDK, or answer questions about a specific C# 15 feature. Use for collection expression arguments, union types, closed class hierarchies, extension indexers, labeled jumps, down-level static interface members, and the opt-in memory safety preview. Use for compiler diagnostics when the code or an SDK upgrade connects them to these features.
---

# C# 15

## Check the project

1. From the project directory, run `dotnet --version` and check the applicable `global.json`, project and shared MSBuild properties for the effective SDK, target framework and language version. Check each relevant target for multi-targeted projects.
2. C# 15 is the default for `net11.0` on the released .NET 11 SDK. Preserve the project's SDK and TFM unless the task includes an upgrade. Keep language-version settings within the project's supported configuration. For an ambiguous compiler version, temporarily use `#error version` to get diagnostic CS8304.
3. Use the feature reference relevant to the task. Check version-sensitive claims against the project's compiler and official documentation. Compile representative changes and exercise important runtime paths, such as default union values reaching a switch.
4. Use the updated memory safety rules only when the user has opted into the preview. Check the pinned compiler and the separate settings for preview syntax, the feature flag and unsafe blocks.

## Feature references

- [Collection expression arguments: `with(...)`](references/collection-expression-arguments.md)
- [Union types](references/union-types.md)
- [Closed hierarchies: `closed`](references/closed-hierarchies.md)
- [Extension indexers](references/extension-indexers.md)
- [Labeled `break` and `continue`](references/labeled-jumps.md)
- [Non-virtual static interface members on older runtimes](references/static-interface-members.md)
- [Memory safety model (preview)](references/memory-safety-preview.md)
- [Other compiler breaking changes in the .NET 11 SDK](references/compiler-breaking-changes.md)

## Key compatibility details

- Union syntax uses runtime types shipped with .NET 11. Check for the required `UnionAttribute` and `IUnion` types before proposing unions on other targets.
- Prefer explicit `null` arms when null or default union values can reach a switch. They retain diagnostics for newly added case types.
- A closed class limits direct subclasses. Seal leaves when the design also needs to prevent external indirect subclasses.
- Match syntax changes to the task and the repository style. A .NET upgrade can preserve existing source idioms.

[Microsoft C# 15 feature overview](https://learn.microsoft.com/dotnet/csharp/whats-new/csharp-15) · [Release and SDK downloads](https://dotnet.microsoft.com/en-us/download/dotnet/11.0)
