using System.Diagnostics;
using System.Globalization;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace WindowsSCP;

public sealed record HostKeyInfo(string Host, int Port, string KeyType, string Fingerprint);
public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime? LastWriteTime);
public sealed record RemoteItem(string Path, bool IsDirectory);
public sealed record TransferProgress(string CurrentFile, long BytesDone, long BytesTotal, int FilesDone, int FilesTotal);
public sealed record TransferResult(int Files, long Bytes);

/// <summary>
/// 1 つの接続先とのセッション。
/// ファイル転送は SCP、フォルダ一覧の取得は SFTP（使えない場合は ls コマンド）で行う。
/// </summary>
public sealed class ScpSession : IDisposable
{
    private readonly Func<HostKeyInfo, bool> _verifyHostKey;
    // ホスト鍵確認は SSH.NET の受信スレッドで呼ばれるため、接続処理とは別のロックにする（デッドロック防止）
    private readonly object _hostKeyLock = new();
    private readonly object _shellLock = new();
    private string? _acceptedFingerprint;

    private ScpClient? _scp;
    private SftpClient? _sftp;
    private SshClient? _ssh;
    private Action<long>? _onBytes;

    public ConnectionProfile Profile { get; }
    public string HomeDirectory { get; private set; } = "/";
    public bool UsesSftp => _sftp is not null;
    public bool HostKeyRejected { get; private set; }

    public ScpSession(ConnectionProfile profile, Func<HostKeyInfo, bool> verifyHostKey)
    {
        Profile = profile;
        _verifyHostKey = verifyHostKey;
    }

    // ---------------------------------------------------------------- 接続

    private ConnectionInfo CreateConnectionInfo()
    {
        var p = Profile;
        AuthenticationMethod[] methods;
        if (p.AuthMethod == AuthMethod.PrivateKey)
        {
            var key = string.IsNullOrEmpty(p.Passphrase)
                ? new PrivateKeyFile(p.KeyPath)
                : new PrivateKeyFile(p.KeyPath, p.Passphrase);
            methods = new AuthenticationMethod[] { new PrivateKeyAuthenticationMethod(p.UserName, key) };
        }
        else
        {
            // パスワード認証を keyboard-interactive で受け付けるサーバーにも対応する
            var kbd = new KeyboardInteractiveAuthenticationMethod(p.UserName);
            kbd.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = p.Password;
            };
            methods = new AuthenticationMethod[] { new PasswordAuthenticationMethod(p.UserName, p.Password), kbd };
        }
        return new ConnectionInfo(p.Host, p.Port, p.UserName, methods) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        var fingerprint = "SHA256:" + e.FingerPrintSHA256;
        lock (_hostKeyLock)
        {
            if (_acceptedFingerprint == fingerprint)
            {
                e.CanTrust = true;
                return;
            }
            e.CanTrust = _verifyHostKey(new HostKeyInfo(Profile.Host, Profile.Port, e.HostKeyName, fingerprint));
            if (e.CanTrust) _acceptedFingerprint = fingerprint;
            else HostKeyRejected = true;
        }
    }

    public void Connect()
    {
        // パスは必ずシェル用にクォートする（リモートでのコマンドインジェクション対策）
        _scp = new ScpClient(CreateConnectionInfo(), RemotePathTransformation.ShellQuote);
        _scp.HostKeyReceived += OnHostKeyReceived;
        _scp.Uploading += (_, e) => _onBytes?.Invoke(e.Uploaded);
        _scp.Downloading += (_, e) => _onBytes?.Invoke(e.Downloaded);
        _scp.Connect();

        var sftp = new SftpClient(CreateConnectionInfo());
        sftp.HostKeyReceived += OnHostKeyReceived;
        try
        {
            sftp.Connect();
            _sftp = sftp;
            HomeDirectory = sftp.WorkingDirectory;
        }
        catch (SshAuthenticationException)
        {
            sftp.Dispose();
            throw;
        }
        catch (SshException)
        {
            // SFTP サブシステムが無いサーバーはシェルコマンドで一覧を取得する
            sftp.Dispose();
            var home = Run("pwd").Trim();
            HomeDirectory = home.StartsWith('/') ? home : "/";
        }
    }

    private SshClient Shell()
    {
        lock (_shellLock)
        {
            if (_ssh is { IsConnected: true }) return _ssh;
            _ssh?.Dispose();
            _ssh = new SshClient(CreateConnectionInfo());
            _ssh.HostKeyReceived += OnHostKeyReceived;
            _ssh.Connect();
            return _ssh;
        }
    }

    private string Run(string command, bool throwOnError = true)
    {
        using var cmd = Shell().RunCommand(command);
        if (throwOnError && cmd.ExitStatus is int code && code != 0)
            throw new IOException(string.IsNullOrWhiteSpace(cmd.Error) ? $"コマンドが失敗しました: {command}" : cmd.Error.Trim());
        return cmd.Result;
    }

    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    // ---------------------------------------------------------------- ファイル操作

    public IReadOnlyList<RemoteEntry> List(string path)
    {
        var result = new List<RemoteEntry>();
        if (_sftp is not null)
        {
            foreach (var f in _sftp.ListDirectory(path))
            {
                if (f.Name is "." or "..") continue;
                var isDir = f.IsDirectory || (f.IsSymbolicLink && IsDirectoryByShell(f.FullName));
                result.Add(new RemoteEntry(f.Name, f.FullName, isDir, isDir ? 0 : f.Length, f.LastWriteTime));
            }
        }
        else
        {
            var output = Run($"ls -1ApL -- {Q(path)}", throwOnError: false);
            foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.TrimEnd('\r');
                var isDir = line.EndsWith('/');
                var name = isDir ? line[..^1] : line;
                if (name.Length == 0) continue;
                result.Add(new RemoteEntry(name, RemotePath.Combine(path, name), isDir, 0, null));
            }
        }
        return result
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private bool IsDirectoryByShell(string path)
    {
        try { return Run($"test -d {Q(path)} && echo D", throwOnError: false).Trim() == "D"; }
        catch { return false; }
    }

    public bool Exists(string path) =>
        _sftp is not null
            ? _sftp.Exists(path)
            : Run($"test -e {Q(path)} && echo Y", throwOnError: false).Trim() == "Y";

    public bool IsDirectory(string path)
    {
        if (_sftp is null) return IsDirectoryByShell(path);
        if (!_sftp.Exists(path)) return false;
        var attr = _sftp.GetAttributes(path);
        return attr.IsDirectory || (attr.IsSymbolicLink && IsDirectoryByShell(path));
    }

    public void CreateDirectory(string path)
    {
        if (_sftp is not null) _sftp.CreateDirectory(path);
        else Run($"mkdir -p -- {Q(path)}");
    }

    public void Delete(string path, bool isDirectory)
    {
        if (_sftp is null)
        {
            Run($"rm -rf -- {Q(path)}");
            return;
        }
        if (isDirectory) DeleteSftpDirectory(path);
        else _sftp.DeleteFile(path);
    }

    private void DeleteSftpDirectory(string path)
    {
        foreach (var f in _sftp!.ListDirectory(path))
        {
            if (f.Name is "." or "..") continue;
            if (f.IsDirectory && !f.IsSymbolicLink) DeleteSftpDirectory(f.FullName);
            else _sftp.DeleteFile(f.FullName);
        }
        _sftp.DeleteDirectory(path);
    }

    private long SizeOf(string remoteFile)
    {
        try
        {
            if (_sftp is not null) return _sftp.GetAttributes(remoteFile).Size;
            var s = Run($"stat -L -c %s -- {Q(remoteFile)}", throwOnError: false).Trim();
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        }
        catch { return 0; }
    }

    // ---------------------------------------------------------------- 転送（SCP）

    public TransferResult Upload(IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var scp = _scp ?? throw new InvalidOperationException("接続されていません。");
        var dirs = new List<string>();
        var files = new List<(string Src, string Dst, long Size)>();

        foreach (var localPath in localPaths)
        {
            var name = Path.GetFileName(localPath.TrimEnd('\\', '/'));
            var dst = RemotePath.Combine(remoteDir, name);
            if (Directory.Exists(localPath)) CollectLocal(localPath, dst, dirs, files);
            else files.Add((localPath, dst, new FileInfo(localPath).Length));
        }

        foreach (var d in dirs)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsDirectory(d)) CreateDirectory(d);
        }

        return RunFiles(files, progress, ct, (src, dst) => scp.Upload(new FileInfo(src), dst));
    }

    private static void CollectLocal(string localDir, string remoteDir, List<string> dirs,
        List<(string, string, long)> files)
    {
        dirs.Add(remoteDir);
        foreach (var f in new DirectoryInfo(localDir).EnumerateFiles())
            files.Add((f.FullName, RemotePath.Combine(remoteDir, f.Name), f.Length));
        foreach (var d in new DirectoryInfo(localDir).EnumerateDirectories())
        {
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // ジャンクションの循環を避ける
            CollectLocal(d.FullName, RemotePath.Combine(remoteDir, d.Name), dirs, files);
        }
    }

    public TransferResult Download(IReadOnlyList<RemoteItem> items, string localDir,
        IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var scp = _scp ?? throw new InvalidOperationException("接続されていません。");
        var dirs = new List<string>();
        var files = new List<(string Src, string Dst, long Size)>();

        foreach (var item in items)
        {
            var dst = Path.Combine(localDir, SafeLocalName(RemotePath.GetName(item.Path)));
            if (item.IsDirectory) CollectRemote(item.Path, dst, dirs, files, ct);
            else files.Add((item.Path, dst, SizeOf(item.Path)));
        }

        foreach (var d in dirs) Directory.CreateDirectory(d);

        return RunFiles(files, progress, ct, (src, dst) =>
        {
            try
            {
                using var fs = File.Create(dst);
                scp.Download(src, fs);
            }
            catch
            {
                TryDeleteLocal(dst); // 途中まで書かれたファイルを残さない
                throw;
            }
        });
    }

    private void CollectRemote(string remoteDir, string localDir, List<string> dirs,
        List<(string, string, long)> files, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        dirs.Add(localDir);
        foreach (var e in List(remoteDir))
        {
            var dst = Path.Combine(localDir, SafeLocalName(e.Name));
            if (e.IsDirectory) CollectRemote(e.FullPath, dst, dirs, files, ct);
            else files.Add((e.FullPath, dst, _sftp is null ? SizeOf(e.FullPath) : e.Size));
        }
    }

    private TransferResult RunFiles(List<(string Src, string Dst, long Size)> files,
        IProgress<TransferProgress>? progress, CancellationToken ct, Action<string, string> transfer)
    {
        long total = files.Sum(f => f.Size);
        long done = 0;
        int count = 0;
        var clock = Stopwatch.StartNew();
        long lastReport = -1000;

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            long baseDone = done;
            string display = f.Src;
            progress?.Report(new TransferProgress(display, done, total, count, files.Count));
            _onBytes = bytes =>
            {
                var now = clock.ElapsedMilliseconds;
                if (now - lastReport < 100) return;
                lastReport = now;
                progress?.Report(new TransferProgress(display, baseDone + bytes, total, count, files.Count));
            };
            try { transfer(f.Src, f.Dst); }
            finally { _onBytes = null; }

            done += f.Size;
            count++;
        }
        progress?.Report(new TransferProgress("", done, total, count, files.Count));
        return new TransferResult(count, done);
    }

    private static string SafeLocalName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var safe = new string(chars).TrimEnd('.', ' ');
        return safe.Length == 0 ? "_" : safe;
    }

    private static void TryDeleteLocal(string path)
    {
        try { File.Delete(path); } catch { /* 無視 */ }
    }

    public void Dispose()
    {
        _scp?.Dispose();
        _sftp?.Dispose();
        _ssh?.Dispose();
        _scp = null;
        _sftp = null;
        _ssh = null;
    }
}

public static class RemotePath
{
    public static string Combine(string dir, string name) =>
        dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public static string GetName(string path)
    {
        var trimmed = path.TrimEnd('/');
        var i = trimmed.LastIndexOf('/');
        return i < 0 ? trimmed : trimmed[(i + 1)..];
    }
}
