using RelaxDesk.Core.Localization;
using System.IO;
using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Diagnostics;

/// <summary>
/// Debug-only startup helper that pulls the latest built native runtime DLLs
/// (RelaxDesk.Native.dll, juice.dll, opus.dll) from the repository build outputs
/// into AppContext.BaseDirectory before any P/Invoke loads them, and verifies
/// that all required modules are present and loadable.
/// </summary>
public static class DebugRuntimeSync
{
    public static bool SyncAndVerify(out string warningMessage)
    {
#if !DEBUG
        warningMessage = "";
        return true;
#else
        string baseDir = AppContext.BaseDirectory;
        string? repoRoot = FindRepoRoot(baseDir);
        var issues = new List<string>();

        var modules = new (string FileName, string BuildHint, string[] RelativeSources)[]
        {
            ("RelaxDesk.Native.dll", "scripts/build-native.ps1", [
                @"build\native\Release\RelaxDesk.Native.dll",
                @"build\native-desktop\Release\RelaxDesk.Native.dll"
            ]),
            ("juice.dll", "scripts/build-ice.ps1", [
                @"build\ice-libjuice-windows\juice.dll"
            ]),
            ("opus.dll", "scripts/build-microphone-opus.ps1", [
                @"build\opus\codec\opus.dll"
            ])
        };

        foreach (var (fileName, hint, relativeSources) in modules)
        {
            string destination = Path.Combine(baseDir, fileName);
            if (repoRoot is not null)
                TryPullNewest(repoRoot, relativeSources, destination);

            if (!File.Exists(destination))
            {
                issues.Add(Strings.Format("Diagnostics.RuntimeMissing", fileName, hint));
            }
            else if (!NativeLibrary.TryLoad(destination, out nint handle))
            {
                issues.Add(Strings.Format("Diagnostics.RuntimeLoadFailed", fileName, hint));
            }
            else
            {
                NativeLibrary.Free(handle);
            }
        }

        if (repoRoot is not null)
        {
            string nativeDll = Path.Combine(baseDir, "RelaxDesk.Native.dll");
            string nativeSrc = Path.Combine(repoRoot, "src", "RelaxDesk.Native");
            if (File.Exists(nativeDll) && Directory.Exists(nativeSrc))
            {
                DateTime dllTime = File.GetLastWriteTimeUtc(nativeDll);
                DateTime? newestSrc = LatestNativeSourceWriteUtc(nativeSrc);
                if (newestSrc is DateTime srcTime && srcTime > dllTime.AddSeconds(2))
                {
                    issues.Add(Strings.Get("Diagnostics.RuntimeStale"));
                }
            }
        }

        if (issues.Count == 0)
        {
            warningMessage = "";
            return true;
        }

        warningMessage = Strings.Format("Diagnostics.RuntimeWarning", string.Join("\n", issues));
        return false;
#endif
    }

#if DEBUG
    private static string? FindRepoRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.targets")))
                return dir.FullName;
        }
        return null;
    }

    private static void TryPullNewest(string repoRoot, string[] relativeSources, string destination)
    {
        FileInfo? newest = null;
        foreach (string relative in relativeSources)
        {
            string candidate = Path.Combine(repoRoot, relative);
            if (!File.Exists(candidate)) continue;
            var info = new FileInfo(candidate);
            if (newest is null || info.LastWriteTimeUtc > newest.LastWriteTimeUtc)
                newest = info;
        }
        if (newest is null) return;

        bool needsCopy = !File.Exists(destination);
        if (!needsCopy)
        {
            var destInfo = new FileInfo(destination);
            needsCopy = newest.LastWriteTimeUtc > destInfo.LastWriteTimeUtc || newest.Length != destInfo.Length;
        }
        if (!needsCopy) return;

        try
        {
            File.Copy(newest.FullName, destination, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Destination may be locked by another running Debug instance; leave as-is.
        }
    }

    private static DateTime? LatestNativeSourceWriteUtc(string nativeSourceDir)
    {
        DateTime? latest = null;
        try
        {
            foreach (string pattern in new[] { "*.cpp", "*.h" })
            {
                foreach (string file in Directory.EnumerateFiles(nativeSourceDir, pattern, SearchOption.TopDirectoryOnly))
                {
                    DateTime write = File.GetLastWriteTimeUtc(file);
                    if (latest is null || write > latest.Value) latest = write;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return latest;
    }
#endif
}
