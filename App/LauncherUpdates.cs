using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace EveSharper.Launcher;

// Keep the original desktop shortcut working even if its folder is read-only.
internal sealed class LauncherUpdates(string root)
{
    internal static LauncherUpdates ForUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EveSharper", "LauncherUpdates"));
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty assembly location identifies our standalone player download.")]
    internal static bool IsPlayerDownload => OperatingSystem.IsWindows() &&
        Assembly.GetEntryAssembly() == typeof(App).Assembly && string.IsNullOrEmpty(typeof(App).Assembly.Location);
    internal static Version RunningVersion
    {
        get { var v = typeof(App).Assembly.GetName().Version!; return new(v.Major,v.Minor,v.Build); }
    }

    string Receipt => Path.Combine(root,"current.dat");
    string Binary(LauncherFeed.LauncherAsset a) => Path.Combine(root,a.Version.ToString(),LauncherFeed.LauncherFile);
    LauncherFeed.LauncherAsset? Read()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Receipt)) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Receipt), null, DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<LauncherFeed.LauncherAsset>(bytes);
    }

    internal string? InstalledAfter(Version current)
    {
        try
        {
            var a = Read();
            if (a == null || a.Version <= current) return null;
            var path = Binary(a);
            using var input = File.OpenRead(path);
            if (input.Length != a.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(input),Convert.FromHexString(a.Digest))) return null;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException) { return null; }
    }

    internal bool StartInstalled(string[] args)
    {
        if (!IsPlayerDownload || InstalledAfter(RunningVersion) is not { } file) return false;
        var start = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        // A portable installation can carry a signed server package alongside the original EXE.
        start.Environment["EVESHARPER_LAUNCHER_FOLDER"] = Environment.GetEnvironmentVariable("EVESHARPER_LAUNCHER_FOLDER") ?? AppContext.BaseDirectory;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        try { using var child = Process.Start(start); return child != null; }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { return false; }
    }

    internal async Task<bool> Stage(LauncherFeed feed, Version current, CancellationToken token, IProgress<bool>? activity = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var next = await feed.NewLauncher(current,token).ConfigureAwait(false);
        if (next == null) return false;
        Directory.CreateDirectory(root);
        // Keep concurrent launcher instances from publishing competing receipts.
        using var guard = new FileStream(Path.Combine(root,"update.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        if (InstalledAfter(current) is { } existing && Version.Parse(Path.GetFileName(Path.GetDirectoryName(existing))!) >= next.Version) return true;
        var directory = Directory.CreateTempSubdirectory("EveSharper-launcher-verify-");
        string staged = Path.Combine(directory.FullName,LauncherFeed.LauncherFile);
        string receipt = Path.Combine(root,Guid.NewGuid().ToString("N")+".pending");
        string destination = Binary(next);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        // Stage on the destination volume so promotion is atomic across portable/removable installs.
        string copy = Path.Combine(Path.GetDirectoryName(destination)!,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            activity?.Report(true);
            await feed.DownloadLauncher(next,staged,token).ConfigureAwait(false);
            var info = FileVersionInfo.GetVersionInfo(staged);
            if (new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart) != next.Version)
                throw new InvalidDataException("The launcher version does not match the release tag.");
            using var verify = Process.Start(new ProcessStartInfo(staged,"--verify-bundle") { UseShellExecute=false, CreateNoWindow=true })
                ?? throw new IOException("Could not verify the new launcher.");
            using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
            check.CancelAfter(TimeSpan.FromMinutes(2));
            try { await verify.WaitForExitAsync(check.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { if (!verify.HasExited) verify.Kill(); await verify.WaitForExitAsync().ConfigureAwait(false); throw; }
            if (verify.ExitCode != 0) throw new InvalidDataException("The new launcher failed its startup check.");
            token.ThrowIfCancellationRequested();
            File.Copy(staged,copy);
            File.Move(copy,destination,true);
            File.WriteAllBytes(receipt, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(next),null,DataProtectionScope.CurrentUser));
            File.Move(receipt,Receipt,true);
            return true;
        }
        finally { activity?.Report(false); File.Delete(copy); File.Delete(receipt); File.Delete(staged); directory.Delete(); }
    }
}
