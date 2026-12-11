using System.Reflection;
using System.Reflection.PortableExecutable;
using PurePatcher.Runtime;
using Verse;

namespace PurePatcher.Process;

// Fork of realloon/PurePatcher@a0c17dc (MIT, see LICENSE): on 1.7 the self-contained
// base directory also holds native DLLs (CLR host, Steam, gfx, ...). Those have no
// managed metadata, so Cecil's ReadAssembly throws BadImageFormatException on the
// first one and aborts the whole collection. Filter to managed PEs (PEReader
// HasMetadata) before Cecil ever sees a path, and skip-always on read failures.
internal static class AssemblyCollector {
    internal const string AssemblyCSharp = "Assembly-CSharp";
    private const string AnnotationsAssembly = "PurePatcher.Annotations";

    // 1.7 is self-contained: the runtime and game assemblies live next to the executable.
    // Only managed PEs are kept: native DLLs shipped next to the executable have no
    // metadata directory and must never reach Cecil.
    internal static IEnumerable<(string, string)> SystemAssemblyPaths() =>
        PartitionSystemDlls().Managed;

    // Single pass over the base directory: managed PEs retained for Cecil, and the
    // names of the native/non-managed DLLs skipped (for the verbose collection summary).
    private static (List<(string, string)> Managed, List<string> SkippedNative) PartitionSystemDlls() {
        var managed = new List<(string, string)>();
        var skippedNative = new List<string>();

        foreach (var asmPath in Directory.GetFiles(AppContext.BaseDirectory, "*.dll")) {
            if (IsManagedPe(asmPath)) {
                managed.Add(($"(System) {Path.GetFileName(asmPath)}", asmPath));
            } else {
                skippedNative.Add(Path.GetFileName(asmPath));
            }
        }

        return (managed, skippedNative);
    }

    private static bool IsManagedPe(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new PEReader(stream);
            return reader.HasMetadata;
        }
        catch (Exception) {
            return false;
        }
    }

    private static ModifiableAssembly? TryAddAssembly(AssemblySet set, string friendlyName, string path) {
        try {
            return set.AddAssembly(friendlyName, path, null);
        }
        catch (BadImageFormatException) {
            Logger.Verbose($"Skipping non-managed or unreadable assembly: {friendlyName} ({path})");
            return null;
        }
    }

    private static string? TryGetAssemblyName(string path) {
        try {
            return AssemblyName.GetAssemblyName(path).Name;
        }
        catch (Exception) {
            return null;
        }
    }

    internal static AssemblySet Collect(PatchState state) {
        var set = new AssemblySet();

        // Always rewrite the pristine file: the installed one may already carry a patch.
        if (TryAddAssembly(set, AssemblyCSharp, state.VanillaAssemblyPath) == null) {
            Logger.Error($"Vanilla {AssemblyCSharp} could not be read, continuing without it");
        }

        var (systemManaged, skippedNative) = PartitionSystemDlls();
        foreach (var (friendlyName, path) in systemManaged) {
            if (Path.GetFileName(path).Equals($"{AssemblyCSharp}.dll", StringComparison.OrdinalIgnoreCase)) continue;

            var added = TryAddAssembly(set, friendlyName, path);
            if (added == null) continue;
            added.AllowPatches = false;
        }

        foreach (var mod in LoadedModManager.RunningModsListForReading) {
            var files = ModAssemblyFiles(mod);

            foreach (var assembly in mod.assemblies.loadedAssemblies) {
                var name = assembly.GetName().Name;

                // Don't add system assemblies packaged by mods
                if (name == null || set.HasAssembly(name)) continue;

                // A patched session loads mod assemblies from the cache, where Location is empty.
                // Native or otherwise unreadable files yield no assembly name and are skipped.
                var path = files.FirstOrDefault(file => TryGetAssemblyName(file.FullName) == name)
                    ?.FullName;
                if (path == null) {
                    Logger.Verbose($"(mod {mod.PackageIdPlayerFacing}) {name} has no file on disk, skipping");
                    continue;
                }

                var added = TryAddAssembly(set, $"(mod {mod.PackageIdPlayerFacing}) {name}", path);
                if (added == null) continue;
                added.SourceAssembly = assembly;
                added.ProcessAttributes = ReferencesAnnotations(added.ModuleDefinition);
            }
        }

        // Opt-in only: Logger.Verbose is a no-op unless "verbose" / PUREPATCHER_VERBOSE=1 was given.
        var systemRetainedExclGame = systemManaged.Count(entry =>
            !Path.GetFileName(entry.Item2).Equals($"{AssemblyCSharp}.dll", StringComparison.OrdinalIgnoreCase));
        Logger.Verbose(
            $"Collection summary: {set.AllAssemblies.Count} assemblies retained in set " +
            $"(system managed={systemManaged.Count} incl. {AssemblyCSharp}.dll added separately as vanilla; " +
            $"system retained excl. {AssemblyCSharp}={systemRetainedExclGame}); " +
            $"skipped native/non-managed={skippedNative.Count}: {string.Join(", ", skippedNative)}");

        return set;
    }

    internal static HashSet<string> ActivePackageIds() {
        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in LoadedModManager.RunningModsListForReading) {
            packageIds.Add(mod.PackageId);
        }

        return packageIds;
    }

    private static List<FileInfo> ModAssemblyFiles(ModContentPack mod) => ModContentPack
        .GetAllFilesForModPreserveOrder(mod, "Assemblies/",
            extension => extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
        .Select(entry => entry.Item2)
        .ToList();

    private static bool ReferencesAnnotations(Mono.Cecil.ModuleDefinition module) => module
        .AssemblyReferences.Any(reference => reference.Name == AnnotationsAssembly);
}