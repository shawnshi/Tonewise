using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Tonewise.SyncHost.Curation;

public interface IFileTrashProvider
{
    (bool Success, string? ErrorMessage) RecycleFile(string fullPath);
    (bool Success, string? ErrorMessage) RecycleDirectory(string fullPath);
    (bool Success, string? ErrorMessage) DeleteFilePermanently(string fullPath);
    (bool Success, string? ErrorMessage) DeleteDirectoryPermanently(string fullPath);
}

public sealed class WindowsShellFileTrashProvider : IFileTrashProvider
{
    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxRecycleOnDelete = 0x00080000;

    public (bool Success, string? ErrorMessage) RecycleFile(string fullPath) =>
        RecycleItemCore(fullPath, isDirectory: false);

    public (bool Success, string? ErrorMessage) RecycleDirectory(string fullPath) =>
        RecycleItemCore(fullPath, isDirectory: true);

    public (bool Success, string? ErrorMessage) DeleteFilePermanently(string fullPath)
    {
        try
        {
            if (!LongPathHelper.FileExists(fullPath))
                return (true, null);

            string ioPath = LongPathHelper.ToExtendedIfLong(fullPath);
            var attrs = File.GetAttributes(ioPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(ioPath, attrs & ~FileAttributes.ReadOnly);
            }
            File.Delete(ioPath);
            return LongPathHelper.FileExists(fullPath)
                ? (false, "文件在删除后仍然存在。")
                : (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public (bool Success, string? ErrorMessage) DeleteDirectoryPermanently(string fullPath)
    {
        try
        {
            if (!LongPathHelper.DirectoryExists(fullPath))
                return (true, null);

            string ioPath = LongPathHelper.ToExtendedIfLong(fullPath);
            ClearReadOnlyAttributesRecursive(ioPath);
            Directory.Delete(ioPath, recursive: true);
            return LongPathHelper.DirectoryExists(fullPath)
                ? (false, "目录在删除后仍然存在。")
                : (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static void ClearReadOnlyAttributesRecursive(string rootDir)
    {
        try
        {
            foreach (string file in LongPathHelper.SafeEnumerateFiles(rootDir, "*.*", recursive: true, skipHiddenDirectories: false))
            {
                string ioFile = LongPathHelper.ToExtendedIfLong(file);
                try
                {
                    var attrs = File.GetAttributes(ioFile);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(ioFile, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                catch
                {
                    // Best-effort attribute cleanup before permanent delete
                }
            }
        }
        catch
        {
            // Ignore enumeration errors and let Directory.Delete report the exact failure
        }
    }

    private static (bool Success, string? ErrorMessage) RecycleItemCore(string fullPath, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "当前平台不支持 Windows 回收站操作。");

        bool exists = isDirectory
            ? LongPathHelper.DirectoryExists(fullPath)
            : LongPathHelper.FileExists(fullPath);
        if (!exists)
            return (true, null);

        string shellPath = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(fullPath));
        if (shellPath.Length >= 255)
        {
            shellPath = LongPathHelper.ToExtendedPath(shellPath);
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ExecuteShellRecycleOnSta(shellPath, fullPath, isDirectory);
        }

        (bool Success, string? ErrorMessage) result = (false, "回收站线程未执行。");
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindows()) return;
                result = ExecuteShellRecycleOnSta(shellPath, fullPath, isDirectory);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (captured is not null)
            return (false, captured.Message);

        return result;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static (bool Success, string? ErrorMessage) ExecuteShellRecycleOnSta(string shellPath, string originalPath, bool isDirectory)
    {
        IFileOperation? fileOp = null;
        IShellItem? shellItem = null;
        try
        {
            Type? opType = Type.GetTypeFromCLSID(ClsidFileOperation);
            if (opType is null)
                return (false, "无法初始化 Windows Shell 文件操作组件。");

            fileOp = (IFileOperation?)Activator.CreateInstance(opType);
            if (fileOp is null)
                return (false, "无法创建 Windows IFileOperation 实例。");

            uint flags = FofSilent | FofNoConfirmation | FofNoErrorUi | FofAllowUndo | FofxRecycleOnDelete;
            int hr = fileOp.SetOperationFlags(flags);
            if (hr < 0)
                return (false, $"设置回收站标志失败 (0x{hr:X8})。");

            Guid iidItem = IidShellItem;
            hr = SHCreateItemFromParsingName(shellPath, IntPtr.Zero, ref iidItem, out shellItem);
            if (hr < 0 || shellItem is null)
                return (false, $"无法解析目标路径到 Shell 项 (0x{hr:X8})。");

            hr = fileOp.DeleteItem(shellItem, IntPtr.Zero);
            if (hr < 0)
                return (false, $"加入回收站队列失败 (0x{hr:X8})。");

            hr = fileOp.PerformOperations();
            bool aborted = false;
            if (fileOp.GetAnyOperationsAborted(out bool anyAborted) >= 0)
            {
                aborted = anyAborted;
            }

            bool stillExists = isDirectory
                ? LongPathHelper.DirectoryExists(originalPath)
                : LongPathHelper.FileExists(originalPath);

            if (hr < 0 || aborted || stillExists)
            {
                string detail = hr < 0 ? $" (HRESULT 0x{hr:X8})" : "";
                return (false, $"当前路径可能不支持回收站或文件正被占用{detail}；可勾选「永久删除」后重试。");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            if (shellItem is not null && Marshal.IsComObject(shellItem))
                Marshal.FinalReleaseComObject(shellItem);
            if (fileOp is not null && Marshal.IsComObject(fileOp))
                Marshal.FinalReleaseComObject(fileOp);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(IntPtr popd);
        [PreserveSig] int SetProperties(IntPtr pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}

public sealed record LibraryDeletionCandidate(
    string TrackUid,
    string RelPath,
    string FullPath,
    string Album = ""
);

public sealed record LibraryDeletionOptions(
    bool PermanentDelete = false,
    bool CleanExclusiveAlbumFolders = false,
    IReadOnlyList<string>? AlbumKeysToCleanOutbox = null
);

public sealed record LibraryDeletionFailure(
    string TrackUid,
    string RelPath,
    string Reason
);

public sealed record LibraryDeletionPlanPreview(
    int TrackCount,
    long TotalBytes,
    IReadOnlyList<string> ExclusiveAlbumDirectories,
    IReadOnlyList<string> SamplePaths
);

public sealed record LibraryDeletionResult(
    IReadOnlyList<string> DeletedTrackUids,
    IReadOnlyList<string> AlreadyMissingTrackUids,
    IReadOnlyList<string> RemovedDirectories,
    IReadOnlyList<LibraryDeletionFailure> Failures,
    int ManifestRowsDeleted,
    int StagingProposalsDeleted,
    int QuickplayPinsPruned,
    int OutboxItemsModified,
    int OutboxItemsRemoved
);

public static class LibraryDeletionService
{
    private static readonly string[] AudioExtensions =
        [".flac", ".mp3", ".wav", ".m4a", ".mp4", ".alac", ".aac", ".ogg", ".opus", ".dsf", ".dff", ".aiff", ".aif", ".wma", ".ape", ".wv", ".m4b", ".mpc", ".tak"];

    public static LibraryDeletionPlanPreview AnalyzeDeletionPlan(
        string musicRoot,
        IReadOnlyList<LibraryDeletionCandidate> candidates)
    {
        if (string.IsNullOrWhiteSpace(musicRoot) || candidates is null || candidates.Count == 0)
            return new LibraryDeletionPlanPreview(0, 0, [], []);

        string normRoot = NormalizeDirectoryPath(musicRoot);
        var distinct = DeduplicateCandidates(candidates);

        long totalBytes = 0;
        var validPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var samplePaths = new List<string>(8);

        foreach (var c in distinct)
        {
            if (!TryResolveSafePathInsideRoot(normRoot, c, out string normFull))
                continue;

            validPaths.Add(normFull);
            if (samplePaths.Count < 8)
            {
                samplePaths.Add(string.IsNullOrWhiteSpace(c.RelPath) ? normFull : c.RelPath);
            }
            if (LongPathHelper.FileExists(normFull))
            {
                try
                {
                    totalBytes += new FileInfo(LongPathHelper.ToExtendedIfLong(normFull)).Length;
                }
                catch
                {
                    // Non-fatal size inspection failure
                }
            }
        }

        var exclusiveDirs = FindExclusiveAlbumDirectories(normRoot, validPaths);
        return new LibraryDeletionPlanPreview(distinct.Count, totalBytes, exclusiveDirs, samplePaths);
    }

    public static LibraryDeletionResult ExecuteDeletion(
        string musicRoot,
        string? manifestDbPath,
        IReadOnlyList<LibraryDeletionCandidate> candidates,
        LibraryDeletionOptions options,
        IFileTrashProvider? trashProvider = null,
        SyncOutboxAndPairingStore? syncStore = null)
    {
        var distinct = DeduplicateCandidates(candidates ?? []);
        if (distinct.Count == 0)
        {
            return new LibraryDeletionResult([], [], [], [], 0, 0, 0, 0, 0);
        }

        if (string.IsNullOrWhiteSpace(musicRoot))
        {
            var rootFailures = distinct.Select(c => new LibraryDeletionFailure(c.TrackUid, c.RelPath, "曲库根目录无效。")).ToList();
            return new LibraryDeletionResult([], [], [], rootFailures, 0, 0, 0, 0, 0);
        }

        var provider = trashProvider ?? new WindowsShellFileTrashProvider();
        string normRoot = NormalizeDirectoryPath(musicRoot);

        var failures = new List<LibraryDeletionFailure>();
        var validCandidates = new List<(LibraryDeletionCandidate Candidate, string NormFullPath)>();
        var validPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in distinct)
        {
            if (!TryResolveSafePathInsideRoot(normRoot, c, out string normFull))
            {
                failures.Add(new LibraryDeletionFailure(c.TrackUid, c.RelPath, "路径超出当前曲库根目录边界，已拒绝删除。"));
                continue;
            }
            validCandidates.Add((c, normFull));
            validPathSet.Add(normFull);
        }

        var deletedUids = new List<string>();
        var missingUids = new List<string>();
        var removedDirs = new List<string>();
        var coveredByDeletedDir = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirsToCheckEmpty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.CleanExclusiveAlbumFolders && validPathSet.Count > 0)
        {
            var exclusiveDirs = FindExclusiveAlbumDirectories(normRoot, validPathSet);
            foreach (string dir in exclusiveDirs)
            {
                if (!LongPathHelper.DirectoryExists(dir))
                    continue;

                var coveredCandidates = validCandidates
                    .Where(v => IsPathInsideDirectory(v.NormFullPath, dir))
                    .ToList();
                if (coveredCandidates.Count == 0)
                    continue;

                var (ok, err) = options.PermanentDelete
                    ? provider.DeleteDirectoryPermanently(dir)
                    : provider.RecycleDirectory(dir);

                if (ok)
                {
                    removedDirs.Add(dir);
                    foreach (var (cand, normFull) in coveredCandidates)
                    {
                        coveredByDeletedDir.Add(normFull);
                        deletedUids.Add(cand.TrackUid);
                        if (!string.IsNullOrWhiteSpace(cand.RelPath))
                            removedRelPaths.Add(cand.RelPath.Replace('\\', '/').TrimStart('/'));
                    }
                    string? parent = Path.GetDirectoryName(dir);
                    if (!string.IsNullOrWhiteSpace(parent))
                        dirsToCheckEmpty.Add(parent);
                }
                else
                {
                    // Fall back to per-file deletion when a folder-level delete fails (e.g. a file inside is locked)
                    _ = err;
                }
            }
        }

        foreach (var (cand, normFull) in validCandidates)
        {
            if (coveredByDeletedDir.Contains(normFull))
                continue;

            if (!LongPathHelper.FileExists(normFull))
            {
                missingUids.Add(cand.TrackUid);
                if (!string.IsNullOrWhiteSpace(cand.RelPath))
                    removedRelPaths.Add(cand.RelPath.Replace('\\', '/').TrimStart('/'));
                string? dir = Path.GetDirectoryName(normFull);
                if (!string.IsNullOrWhiteSpace(dir))
                    dirsToCheckEmpty.Add(dir);
                continue;
            }

            var (ok, err) = options.PermanentDelete
                ? provider.DeleteFilePermanently(normFull)
                : provider.RecycleFile(normFull);

            if (ok)
            {
                deletedUids.Add(cand.TrackUid);
                if (!string.IsNullOrWhiteSpace(cand.RelPath))
                    removedRelPaths.Add(cand.RelPath.Replace('\\', '/').TrimStart('/'));
                string? dir = Path.GetDirectoryName(normFull);
                if (!string.IsNullOrWhiteSpace(dir))
                    dirsToCheckEmpty.Add(dir);
            }
            else
            {
                failures.Add(new LibraryDeletionFailure(cand.TrackUid, cand.RelPath, err ?? "删除文件失败。"));
            }
        }

        foreach (string dir in dirsToCheckEmpty)
        {
            CleanupEmptyAncestors(dir, normRoot, removedDirs);
        }

        var removedOnDiskUids = deletedUids
            .Concat(missingUids)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var affectedAlbums = validCandidates
            .Where(v => removedOnDiskUids.Contains(v.Candidate.TrackUid, StringComparer.Ordinal))
            .Select(v => v.Candidate.Album?.Trim())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        int manifestRowsDeleted = 0;
        var emptyAlbumKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.AlbumKeysToCleanOutbox is not null)
        {
            foreach (string key in options.AlbumKeysToCleanOutbox)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    emptyAlbumKeys.Add(key.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(manifestDbPath) && File.Exists(manifestDbPath) && removedOnDiskUids.Count > 0)
        {
            manifestRowsDeleted = DeleteManifestRows(manifestDbPath, removedOnDiskUids, affectedAlbums, emptyAlbumKeys);
            CleanupKnownSkips(manifestDbPath, removedOnDiskUids, removedRelPaths);
        }

        int stagingDeleted = 0;
        int pinsPruned = 0;
        if (!string.IsNullOrWhiteSpace(manifestDbPath) && removedOnDiskUids.Count > 0)
        {
            string stateDbPath = DesktopStateStore.ResolveStateDbPath(manifestDbPath);
            if (File.Exists(stateDbPath))
            {
                (stagingDeleted, pinsPruned) = DesktopStateStore.CleanupDeletedTracks(
                    stateDbPath,
                    removedOnDiskUids,
                    emptyAlbumKeys);
            }
        }

        int outboxModified = 0;
        int outboxRemoved = 0;
        if (syncStore is not null && (removedOnDiskUids.Count > 0 || emptyAlbumKeys.Count > 0))
        {
            (outboxModified, outboxRemoved) = syncStore.RemoveDeletedTracksAndAlbumsFromOutbox(
                removedOnDiskUids,
                emptyAlbumKeys);
        }

        return new LibraryDeletionResult(
            DeletedTrackUids: deletedUids,
            AlreadyMissingTrackUids: missingUids,
            RemovedDirectories: removedDirs,
            Failures: failures,
            ManifestRowsDeleted: manifestRowsDeleted,
            StagingProposalsDeleted: stagingDeleted,
            QuickplayPinsPruned: pinsPruned,
            OutboxItemsModified: outboxModified,
            OutboxItemsRemoved: outboxRemoved
        );
    }

    private static List<LibraryDeletionCandidate> DeduplicateCandidates(IReadOnlyList<LibraryDeletionCandidate> candidates)
    {
        var seenUids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<LibraryDeletionCandidate>(candidates.Count);
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c.TrackUid) || !seenUids.Add(c.TrackUid))
                continue;
            result.Add(c);
        }
        return result;
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(LongPathHelper.StripExtendedPrefix(path)).TrimEnd('\\', '/');

    private static bool TryResolveSafePathInsideRoot(string normRoot, LibraryDeletionCandidate candidate, out string normFullPath)
    {
        normFullPath = "";
        string raw = !string.IsNullOrWhiteSpace(candidate.FullPath)
            ? candidate.FullPath
            : (!string.IsNullOrWhiteSpace(candidate.RelPath)
                ? Path.Combine(normRoot, candidate.RelPath.Replace('/', Path.DirectorySeparatorChar))
                : "");

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        try
        {
            string cleaned = LongPathHelper.StripExtendedPrefix(raw);
            string full = Path.GetFullPath(cleaned).TrimEnd('\\', '/');
            if (!IsPathInsideDirectory(full, normRoot))
                return false;

            string rel = Path.GetRelativePath(normRoot, full).Replace('\\', '/');
            if (rel.StartsWith("../", StringComparison.Ordinal)
                || string.Equals(rel, "..", StringComparison.Ordinal)
                || rel.StartsWith(".tonewise/", StringComparison.OrdinalIgnoreCase)
                || rel.Equals(".tonewise", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith("Playlists/", StringComparison.OrdinalIgnoreCase)
                || rel.Equals("Playlists", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            normFullPath = full;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPathInsideDirectory(string fullPath, string directoryPath)
    {
        string normDir = directoryPath.TrimEnd('\\', '/');
        string normFile = fullPath.TrimEnd('\\', '/');
        return normFile.Length > normDir.Length
            && normFile.StartsWith(normDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> FindExclusiveAlbumDirectories(string normRoot, HashSet<string> candidateFilePaths)
    {
        if (candidateFilePaths.Count == 0)
            return [];

        var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string filePath in candidateFilePaths)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string normDir = dir.TrimEnd('\\', '/');
            if (IsEligibleAlbumDirectory(normDir, normRoot))
            {
                candidateDirs.Add(normDir);
                if (IsDiscSubfolderName(Path.GetFileName(normDir)))
                {
                    string? parentDir = Path.GetDirectoryName(normDir)?.TrimEnd('\\', '/');
                    if (!string.IsNullOrWhiteSpace(parentDir) && IsEligibleAlbumDirectory(parentDir, normRoot))
                    {
                        candidateDirs.Add(parentDir);
                    }
                }
            }
        }

        var exclusive = new List<string>();
        foreach (string dir in candidateDirs.OrderBy(d => d.Length))
        {
            if (!LongPathHelper.DirectoryExists(dir))
                continue;

            int audioCount = 0;
            bool hasForeignAudio = false;
            foreach (string file in LongPathHelper.SafeEnumerateFiles(dir, "*.*", recursive: true, skipHiddenDirectories: false))
            {
                string ext = Path.GetExtension(file);
                if (!AudioExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;

                audioCount++;
                string normAudio = Path.GetFullPath(LongPathHelper.StripExtendedPrefix(file)).TrimEnd('\\', '/');
                if (!candidateFilePaths.Contains(normAudio))
                {
                    hasForeignAudio = true;
                    break;
                }
            }

            if (audioCount > 0 && !hasForeignAudio)
            {
                exclusive.Add(dir);
            }
        }

        // Keep only the top-most exclusive ancestor so multi-disc albums delete as one unit
        var topLevel = new List<string>();
        foreach (string dir in exclusive.OrderBy(d => d.Length))
        {
            bool coveredByAncestor = topLevel.Any(ancestor => IsPathInsideDirectory(dir, ancestor));
            if (!coveredByAncestor)
            {
                topLevel.Add(dir);
            }
        }

        return topLevel;
    }

    private static bool IsEligibleAlbumDirectory(string normDir, string normRoot)
    {
        if (!IsPathInsideDirectory(normDir, normRoot))
            return false;

        string rel = Path.GetRelativePath(normRoot, normDir).Replace('\\', '/');
        string firstSegment = rel.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return !string.Equals(firstSegment, ".tonewise", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(firstSegment, "Playlists", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDiscSubfolderName(string? folderName) =>
        !string.IsNullOrWhiteSpace(folderName)
        && System.Text.RegularExpressions.Regex.IsMatch(
            folderName,
            @"^(?:CD|Disc|Disk)\s*\d{1,2}(?:\b|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static void CleanupEmptyAncestors(string startDir, string normRoot, List<string> removedDirs)
    {
        string cur = startDir.TrimEnd('\\', '/');
        while (!string.IsNullOrWhiteSpace(cur)
            && IsEligibleAlbumDirectory(cur, normRoot)
            && LongPathHelper.DirectoryExists(cur))
        {
            try
            {
                string extCur = LongPathHelper.ToExtendedIfLong(cur);
                if (Directory.EnumerateFileSystemEntries(extCur).Any())
                    break;

                Directory.Delete(extCur, recursive: false);
                removedDirs.Add(cur);
                string? parent = Path.GetDirectoryName(cur)?.TrimEnd('\\', '/');
                if (string.IsNullOrWhiteSpace(parent)) break;
                cur = parent;
            }
            catch
            {
                break;
            }
        }
    }

    private static int DeleteManifestRows(
        string manifestDbPath,
        IReadOnlyList<string> removedUids,
        IReadOnlyList<string> affectedAlbums,
        HashSet<string> emptyAlbumKeys)
    {
        using var conn = TonewiseSqlite.OpenReadWrite(manifestDbPath);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);

        int deletedCount = 0;
        const int batchSize = 500;
        for (int offset = 0; offset < removedUids.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, removedUids.Count - offset);
            var paramNames = Enumerable.Range(0, count).Select(i => $"$u{i}").ToArray();
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM tracks WHERE track_uid IN ({string.Join(", ", paramNames)});";
            for (int i = 0; i < count; i++)
            {
                del.Parameters.AddWithValue(paramNames[i], removedUids[offset + i]);
            }
            deletedCount += del.ExecuteNonQuery();
        }

        if (affectedAlbums.Count > 0)
        {
            var remainingAlbums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int offset = 0; offset < affectedAlbums.Count; offset += batchSize)
            {
                int count = Math.Min(batchSize, affectedAlbums.Count - offset);
                var paramNames = Enumerable.Range(0, count).Select(i => $"$a{i}").ToArray();
                using var sel = conn.CreateCommand();
                sel.Transaction = tx;
                sel.CommandText = $"SELECT DISTINCT album FROM tracks WHERE album IS NOT NULL AND lower(album) IN ({string.Join(", ", paramNames)});";
                for (int i = 0; i < count; i++)
                {
                    sel.Parameters.AddWithValue(paramNames[i], affectedAlbums[offset + i].ToLowerInvariant());
                }
                using var r = sel.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0))
                        remainingAlbums.Add(r.GetString(0));
                }
            }

            foreach (string alb in affectedAlbums)
            {
                if (!remainingAlbums.Contains(alb))
                {
                    emptyAlbumKeys.Add(alb);
                }
            }
        }

        tx.Commit();
        return deletedCount;
    }

    private static void CleanupKnownSkips(
        string manifestDbPath,
        IReadOnlyList<string> removedUids,
        HashSet<string> removedRelPaths)
    {
        string skipsPath = Path.Combine(Path.GetDirectoryName(manifestDbPath) ?? ".", "scan_known_skips.json");
        if (!File.Exists(skipsPath))
            return;

        try
        {
            var uidSet = removedUids.ToHashSet(StringComparer.Ordinal);
            string json = File.ReadAllText(skipsPath);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return;

            var kept = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.OrdinalIgnoreCase);
            bool modified = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string normRel = prop.Name.Replace('\\', '/').TrimStart('/');
                string? canonUid = prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object
                    && prop.Value.TryGetProperty("CanonicalTrackUid", out var cu)
                    && cu.ValueKind == System.Text.Json.JsonValueKind.String
                    ? cu.GetString()
                    : null;

                if (removedRelPaths.Contains(normRel) || (!string.IsNullOrEmpty(canonUid) && uidSet.Contains(canonUid)))
                {
                    modified = true;
                    continue;
                }
                kept[prop.Name] = prop.Value.Clone();
            }

            if (!modified) return;

            if (kept.Count == 0)
            {
                File.Delete(skipsPath);
            }
            else
            {
                string updated = System.Text.Json.JsonSerializer.Serialize(
                    kept,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(skipsPath, updated);
            }
        }
        catch
        {
            // Non-fatal: scan_known_skips.json is a rebuildable optimization cache
        }
    }
}
