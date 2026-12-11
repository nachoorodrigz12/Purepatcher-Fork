> ## Maintenance fork for RimWorld 1.7 (Waylith)
>
> This is a maintenance fork of [realloon/PurePatcher](https://github.com/realloon/PurePatcher)
> (MIT), based on upstream commit `a0c17dc`. It exists only to keep PurePatcher working on
> RimWorld 1.7 (Waylith). If the upstream author asks for it to be taken down, it will be.
> Prefer the original repository once these fixes land upstream.
>
> What it fixes (one commit on top of `a0c17dc`):
>
> 1. **Collection filter:** system DLLs are filtered with `PEReader.HasMetadata` before Mono.Cecil
>    ever sees them, and unreadable files are skipped per file. Before, a native DLL next to the
>    game executable threw `BadImageFormatException`, aborted collection, and the game continued unpatched.
> 2. **External replacer helper:** a self-contained single-file `PurePatcherReplacer.exe` replaces the
>    installed `Assembly-CSharp.dll` after the game exits and then relaunches it, with no dependency
>    on `DOTNET_ROOT` or a global .NET install.
> 3. **Duplicate replacements:** a second `[ReplaceMethod]` for the same target now logs a warning
>    naming both methods (the last one wins) instead of failing the whole patch run.
> 4. **Restore mode:** the helper supports `--restore <backup> <target>` to copy a verified backup
>    back over the target without relaunching the game.
>
> Upstream license (MIT) and credits below and in `LICENSE` are unchanged.

---

# PurePatcher

[![PurePatcher.Annotations](https://img.shields.io/nuget/v/PurePatcher.Annotations?label=PurePatcher.Annotations)](https://www.nuget.org/packages/PurePatcher.Annotations)

PurePatcher is a library for structured assembly rewriting.

It provides an annotation package for mod projects, and a runtime mod that applies the requested rewrites in RimWorld.

## Features

- Add fields to existing game types.
- Bind and initialize added fields.
- Replace target method bodies with structured C# methods.

Rewrites are applied only at load time, and patched code has no persistent runtime overhead.

## Usage

Add the annotation package to your `.csproj`:

```xml
<ItemGroup>
    <PackageReference Include="PurePatcher.Annotations" Version="1.9.0" PrivateAssets="all" ExcludeAssets="runtime" />
</ItemGroup>
```

Like Harmony, PurePatcher requires runtime support from the [PurePatcher mod](https://steamcommunity.com/sharedfiles/filedetails/?id=3755504957).

Declare the dependency in your `About.xml`:

```xml
<modDependencies>
  <li>
    <packageId>Vortex.PurePatcher</packageId>
    <displayName>PurePatcher</displayName>
    <steamWorkshopUrl>steam://url/CommunityFilePage/3755504957</steamWorkshopUrl>
  </li>
</modDependencies>
```

For documentation on using the `PurePatcher.Annotations` API, see the [PurePatcher wiki](https://github.com/realloon/PurePatcher/wiki).

## Example

```cs
using RimWorld;
using PurePatcher.Annotations;

public static class RefuelablePatch {
    [AddField]
    [DefaultValue(0)]
    private static extern ref int InspectCount(this CompRefuelable comp);

    [ReplaceMethod(typeof(CompRefuelable), nameof(CompRefuelable.CompInspectStringExtra))]
    public static string CompInspectStringExtra(CompRefuelable comp) {
        comp.InspectCount() += 1;
        return $"{comp.Props.FuelLabel}: {comp.Fuel} ({comp.InspectCount()})";
    }
}
```

## How It Works

PurePatcher rewrites assemblies at game load time. It uses Mono.Cecil to modify IL, then loads the rewritten assembly bytes before the game continues.

## Acknowledgments

PurePatcher is forked from [Prepatcher](https://github.com/Zetrith/Prepatcher), and builds on [Harmony](https://github.com/pardeike/Harmony), [MonoMod](https://github.com/monomod/monomod), and [Mono.Cecil](https://github.com/jbevain/cecil).
