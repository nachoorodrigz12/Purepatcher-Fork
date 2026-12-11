using System.Runtime.Loader;
using Mono.Cecil;
using PurePatcher.Process;

namespace PurePatcher.Runtime;

internal static class PatchInstaller {
    // Returns true when the installed file could not be replaced in place (it is locked by
    // this running process) and the external replacer was launched instead; the caller then
    // quits the game without requesting a restart so the helper can take over.
    internal static bool Write(AssemblySet set, PatchState state, string fingerprint) {
        var cacheFolder = state.CacheFolder(fingerprint);
        var main = set.FindAssembly(AssemblyCollector.AssemblyCSharp) ??
                   throw new InvalidOperationException("Assembly-CSharp is missing from the assembly set.");

        foreach (var assembly in set.AllAssemblies.Where(candidate => candidate.Modified && candidate != main)) {
            assembly.SerializeToByteArray();
            PatchState.WriteAtomic(
                Path.Combine(cacheFolder, ReloadRedirectTemplate.CachedFileName(assembly.SourcePath)), assembly.Bytes!);
        }

        main.SerializeToByteArray();
        Validate(main.Bytes!);

        PatchState.WriteAtomic(state.PatchedAssemblyPath(fingerprint), main.Bytes!);
        try {
            PatchState.WriteAtomic(state.InstalledAssemblyPath, main.Bytes!);
            return false;
        } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) {
            // The installed Assembly-CSharp is in use by this process, so the move over it
            // is denied (and leaves its .tmp behind). The patched copy is already safe in
            // savedata as the helper's source; hand the replacement to the external helper.
            try {
                File.Delete(state.InstalledAssemblyPath + ".tmp");
            } catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException) { }

            Logger.Info($"Could not replace the installed Assembly-CSharp in place ({ex.GetType().Name}: {ex.Message}); " +
                        "attempting external replacement.");
            return ExternalReplacement.TryLaunch(state, fingerprint);
        }
    }

    private static void Validate(byte[] bytes) {
        using (var module = ModuleDefinition.ReadModule(new MemoryStream(bytes))) {
            _ = module.Types.Count;
        }

        var context = new AssemblyLoadContext("PurePatcher.Validation", true);
        try {
            var assembly = context.LoadFromStream(new MemoryStream(bytes));
            assembly.GetTypes();
        } finally {
            context.Unload();
        }
    }
}