using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.VisualBasic.FileIO;
using Renci.SshNet.Common;

namespace WindowsSCP;

internal enum NodeKind { Drive, Folder, File, RemoteRoot, Placeholder }

internal sealed record NodeData(NodeKind Kind, string Path);

internal sealed record DragPayload(bool FromRemote, string Path, NodeKind Kind);

public sealed class MainForm : Form
{
    private const string DragFormat = "WindowsSCP.TreeItem";

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly IconCache _icons = new();
    private ScpSession? _session;
    private CancellationTokenSource? _transferCts;
    private bool _busy;

    // ドラッグ中の状態
    private DragPayload? _dragPayload;
    private TreeNode? _dropHighlight;
    private TreeNode? _hoverNode;
    private long _hoverSince;

    // UI
    private readonly TreeView _localTree = CreateTree();
    private readonly TreeView _remoteTree = CreateTree();
    private readonly Label _localPathLabel = CreatePathLabel();
    private readonly Label _remotePathLabel = CreatePathLabel();
    private readonly Button _btnUpload = CreateTransferButton("アップロード  ▶");
    private readonly Button _btnDownload = CreateTransferButton("◀  ダウンロード");
    private readonly ToolStripButton _btnConnect = new("接続...") { DisplayStyle = ToolStripItemDisplayStyle.Text };
    private readonly ToolStripButton _btnDisconnect = new("切断") { DisplayStyle = ToolStripItemDisplayStyle.Text };
    private readonly ToolStripButton _btnRefresh = new("最新の情報に更新 (F5)") { DisplayStyle = ToolStripItemDisplayStyle.Text };
    private readonly ToolStripButton _btnHidden = new("隠しファイルを表示") { DisplayStyle = ToolStripItemDisplayStyle.Text, CheckOnClick = true };
    private readonly ToolStripLabel _lblConnection = new("未接続");
    private readonly ToolStripStatusLabel _statusLabel = new("準備完了") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar _progressBar = new() { Maximum = 1000, Size = new Size(220, 16), Visible = false };
    private readonly ToolStripButton _btnCancel = new("中止") { Visible = false };
    private readonly TextBox _log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        BackColor = SystemColors.Window,
    };

    public MainForm()
    {
        Text = "WindowsSCP";
        Font = SystemFonts.MessageBoxFont ?? Font;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1100, 720);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { /* 既定アイコン */ }

        BuildLayout();
        WireEvents();

        _btnHidden.Checked = _settings.ShowHidden;
        _localTree.ImageList = _icons.List;
        _remoteTree.ImageList = _icons.List;

        InitLocalTree();
        ShowRemoteHint();
        UpdateUiState();
        Log("起動しました。［接続...］から転送先に接続してください。");
    }

    // ================================================================ レイアウト

    private static TreeView CreateTree() => new()
    {
        Dock = DockStyle.Fill,
        HideSelection = false,
        AllowDrop = true,
        ShowNodeToolTips = true,
        FullRowSelect = false,
        ShowLines = true,
        BorderStyle = BorderStyle.None,
    };

    private static Label CreatePathLabel() => new()
    {
        Dock = DockStyle.Top,
        AutoEllipsis = true,
        Height = 22,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(4, 0, 4, 0),
        ForeColor = SystemColors.GrayText,
    };

    private static Button CreateTransferButton(string text) => new()
    {
        Text = text,
        Width = 130,
        Height = 40,
        Anchor = AnchorStyles.None,
    };

    private static Control CreatePane(string title, Label pathLabel, TreeView tree)
    {
        var header = new Label
        {
            Text = title,
            Dock = DockStyle.Top,
            Height = 26,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(4, 0, 4, 0),
            Font = new Font(SystemFonts.MessageBoxFont ?? Control.DefaultFont, FontStyle.Bold),
            BackColor = SystemColors.ControlLight,
        };
        var border = new Panel { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
        border.Controls.Add(tree);
        border.Controls.Add(pathLabel);
        border.Controls.Add(header);
        return border;
    }

    private void BuildLayout()
    {
        var toolStrip = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 2, 6, 2) };
        toolStrip.Items.AddRange(new ToolStripItem[]
        {
            _btnConnect, _btnDisconnect, new ToolStripSeparator(),
            _btnRefresh, _btnHidden, new ToolStripSeparator(),
            _lblConnection,
        });

        var middle = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        middle.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        middle.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        middle.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        middle.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        middle.Controls.Add(_btnUpload, 0, 1);
        middle.Controls.Add(_btnDownload, 0, 2);
        _btnUpload.Margin = new Padding(3, 3, 3, 12);

        var panes = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Padding = new Padding(6) };
        panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panes.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panes.Controls.Add(CreatePane("ローカル（この PC）", _localPathLabel, _localTree), 0, 0);
        panes.Controls.Add(middle, 1, 0);
        panes.Controls.Add(CreatePane("リモート（転送先）", _remotePathLabel, _remoteTree), 2, 0);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            FixedPanel = FixedPanel.Panel2,
        };
        split.Panel1.Controls.Add(panes);
        var logBox = new GroupBox { Text = "ログ", Dock = DockStyle.Fill, Padding = new Padding(6) };
        logBox.Controls.Add(_log);
        split.Panel2.Controls.Add(logBox);

        var status = new StatusStrip();
        status.Items.AddRange(new ToolStripItem[] { _statusLabel, _progressBar, _btnCancel });

        Controls.Add(split);
        Controls.Add(toolStrip);
        Controls.Add(status);

        Load += (_, _) =>
        {
            split.SplitterDistance = Math.Max(200, split.Height - 150);
        };

        _localTree.ContextMenuStrip = BuildContextMenu(remote: false);
        _remoteTree.ContextMenuStrip = BuildContextMenu(remote: true);
    }

    private ContextMenuStrip BuildContextMenu(bool remote)
    {
        var menu = new ContextMenuStrip();
        var transfer = new ToolStripMenuItem(remote ? "ダウンロード（← ローカルの選択フォルダへ）" : "アップロード（→ リモートの選択フォルダへ）");
        transfer.Click += (_, _) => { if (remote) Download_Click(); else Upload_Click(); };
        var refresh = new ToolStripMenuItem("最新の情報に更新", null, (_, _) => _ = RefreshNodeAsync(remote ? _remoteTree : _localTree, (remote ? _remoteTree : _localTree).SelectedNode)) { ShortcutKeyDisplayString = "F5" };
        var newFolder = new ToolStripMenuItem("新しいフォルダ...", null, (_, _) => _ = NewFolderAsync(remote));
        var delete = new ToolStripMenuItem("削除", null, (_, _) => _ = DeleteAsync(remote)) { ShortcutKeyDisplayString = "Del" };
        menu.Items.Add(transfer);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(refresh);
        menu.Items.Add(newFolder);
        menu.Items.Add(delete);
        if (!remote)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("エクスプローラーで開く", null, (_, _) => OpenInExplorer()));
        }
        menu.Opening += (_, e) =>
        {
            var tree = remote ? _remoteTree : _localTree;
            var data = Data(tree.SelectedNode);
            bool connected = _session is not null;
            if (remote && !connected) { e.Cancel = true; return; }
            transfer.Enabled = !_busy && connected && data?.Kind is NodeKind.File or NodeKind.Folder;
            newFolder.Enabled = !_busy && data is not null && data.Kind != NodeKind.Placeholder;
            delete.Enabled = !_busy && data?.Kind is NodeKind.File or NodeKind.Folder;
        };
        return menu;
    }

    private void WireEvents()
    {
        _btnConnect.Click += async (_, _) => await ConnectAsync();
        _btnDisconnect.Click += (_, _) => Disconnect();
        _btnRefresh.Click += async (_, _) => await RefreshAllAsync();
        _btnHidden.CheckedChanged += async (_, _) =>
        {
            _settings.ShowHidden = _btnHidden.Checked;
            await RefreshAllAsync();
        };
        _btnUpload.Click += (_, _) => Upload_Click();
        _btnDownload.Click += (_, _) => Download_Click();
        _btnCancel.Click += (_, _) =>
        {
            _transferCts?.Cancel();
            _btnCancel.Enabled = false;
            Log("中止を要求しました（現在のファイルの転送完了後に停止します）。");
        };

        foreach (var tree in new[] { _localTree, _remoteTree })
        {
            tree.AfterSelect += (_, _) => UpdateUiState();
            tree.AfterExpand += (_, e) => SetFolderIcon(e.Node, open: true);
            tree.AfterCollapse += (_, e) => SetFolderIcon(e.Node, open: false);
            tree.NodeMouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Right) ((TreeView)s!).SelectedNode = e.Node;
            };
            tree.ItemDrag += Tree_ItemDrag;
            tree.DragOver += Tree_DragOver;
            tree.DragDrop += Tree_DragDrop;
            tree.DragLeave += (_, _) => SetDropHighlight(null);
        }
        _localTree.BeforeExpand += LocalTree_BeforeExpand;
        _remoteTree.BeforeExpand += RemoteTree_BeforeExpand;

        KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F5)
            {
                e.Handled = true;
                await RefreshAllAsync();
            }
            else if (e.KeyCode == Keys.Delete && (ActiveControl == _localTree || ActiveControl == _remoteTree))
            {
                e.Handled = true;
                await DeleteAsync(ActiveControl == _remoteTree);
            }
        };

        FormClosing += (_, e) =>
        {
            if (_busy && MessageBox.Show(this, "転送中です。終了しますか？", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _settings.Save();
            _transferCts?.Cancel();
            _session?.Dispose();
        };
    }

    // ================================================================ ツリー共通

    private static NodeData? Data(TreeNode? node) => node?.Tag as NodeData;

    private static bool IsContainer(NodeKind kind) => kind is NodeKind.Drive or NodeKind.Folder or NodeKind.RemoteRoot;

    private static TreeNode? ContainerOf(TreeNode? node)
    {
        var data = Data(node);
        if (data is null) return null;
        if (IsContainer(data.Kind)) return node;
        return ContainerOf(node!.Parent);
    }

    private static bool HasPlaceholder(TreeNode node) =>
        node.Nodes.Count == 1 && Data(node.Nodes[0])?.Kind == NodeKind.Placeholder;

    private TreeNode MakeNode(string text, NodeKind kind, string path, string imageKey, string? tooltip = null)
    {
        var node = new TreeNode(text)
        {
            Tag = new NodeData(kind, path),
            ImageKey = imageKey,
            SelectedImageKey = imageKey,
            ToolTipText = tooltip ?? path,
        };
        if (IsContainer(kind)) node.Nodes.Add(MakePlaceholder("読み込み中…"));
        return node;
    }

    private static TreeNode MakePlaceholder(string text) => new(text)
    {
        Tag = new NodeData(NodeKind.Placeholder, ""),
        ImageKey = "blank",
        SelectedImageKey = "blank",
        ForeColor = SystemColors.GrayText,
    };

    private static void SetFolderIcon(TreeNode? node, bool open)
    {
        if (Data(node)?.Kind != NodeKind.Folder) return;
        node!.ImageKey = node.SelectedImageKey = open ? "folderopen" : "folder";
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int i = 0;
        while (value >= 1024 && i < units.Length - 1)
        {
            value /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes} B" : $"{value:0.0} {units[i]}";
    }

    // ================================================================ ローカルツリー

    private void InitLocalTree()
    {
        _localTree.BeginUpdate();
        _localTree.Nodes.Clear();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var specials = new (string Name, string Path)[]
        {
            ("デスクトップ", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("ドキュメント", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("ダウンロード", Path.Combine(home, "Downloads")),
            (Path.GetFileName(home), home),
        };
        foreach (var (name, path) in specials)
        {
            if (Directory.Exists(path)) _localTree.Nodes.Add(MakeNode(name, NodeKind.Folder, path, "folder"));
        }
        foreach (var drive in DriveInfo.GetDrives())
        {
            string label = drive.Name.TrimEnd('\\');
            try
            {
                if (drive.IsReady && !string.IsNullOrEmpty(drive.VolumeLabel)) label = $"{drive.VolumeLabel} ({label})";
            }
            catch { /* 準備できていないドライブ */ }
            _localTree.Nodes.Add(MakeNode(label, NodeKind.Drive, drive.RootDirectory.FullName, "drive"));
        }
        _localTree.EndUpdate();
    }

    private void LocalTree_BeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        if (e.Node is not null && HasPlaceholder(e.Node)) LoadLocalChildren(e.Node);
    }

    private void LoadLocalChildren(TreeNode node)
    {
        var path = Data(node)!.Path;
        var expanded = ExpandedChildPaths(node);
        _localTree.BeginUpdate();
        try
        {
            node.Nodes.Clear();
            var dir = new DirectoryInfo(path);
            bool showHidden = _settings.ShowHidden;
            bool Visible(FileSystemInfo i) =>
                showHidden || (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;

            foreach (var d in dir.EnumerateDirectories().Where(Visible).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                node.Nodes.Add(MakeNode(d.Name, NodeKind.Folder, d.FullName, "folder"));

            foreach (var f in dir.EnumerateFiles().Where(Visible).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                node.Nodes.Add(MakeNode(f.Name, NodeKind.File, f.FullName, _icons.ForFile(f.Name),
                    $"{f.FullName}\n{FormatSize(f.Length)}  {f.LastWriteTime:yyyy/MM/dd HH:mm}"));
        }
        catch (Exception ex)
        {
            node.Nodes.Clear();
            node.Nodes.Add(MakePlaceholder("（開けません: " + ex.Message + "）"));
        }
        finally
        {
            _localTree.EndUpdate();
        }
        ReExpand(node, expanded);
    }

    // ================================================================ リモートツリー

    private void InitRemoteTree()
    {
        _remoteTree.BeginUpdate();
        _remoteTree.Nodes.Clear();
        if (_session is not null)
        {
            var home = _session.HomeDirectory;
            _remoteTree.Nodes.Add(MakeNode($"ホーム  ({home})", NodeKind.RemoteRoot, home, "server"));
            if (home != "/") _remoteTree.Nodes.Add(MakeNode("ルート  (/)", NodeKind.RemoteRoot, "/", "server"));
        }
        _remoteTree.EndUpdate();
        if (_remoteTree.Nodes.Count > 0)
        {
            _remoteTree.SelectedNode = _remoteTree.Nodes[0];
            _remoteTree.Nodes[0].Expand();
        }
    }

    private void ShowRemoteHint()
    {
        _remoteTree.Nodes.Clear();
        _remoteTree.Nodes.Add(MakePlaceholder("未接続 ―［接続...］から接続してください"));
    }

    private async void RemoteTree_BeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        var node = e.Node;
        if (node is null || !HasPlaceholder(node)) return;
        node.Nodes[0].Text = "読み込み中…";
        await LoadRemoteChildrenAsync(node);
    }

    private async Task LoadRemoteChildrenAsync(TreeNode node)
    {
        var session = _session;
        if (session is null) return;
        var path = Data(node)!.Path;
        var expanded = ExpandedChildPaths(node);
        try
        {
            var entries = await Task.Run(() => session.List(path));
            if (session != _session || node.TreeView is null) return; // 切断済み
            bool showHidden = _settings.ShowHidden;
            _remoteTree.BeginUpdate();
            node.Nodes.Clear();
            foreach (var entry in entries)
            {
                if (!showHidden && entry.Name.StartsWith('.')) continue;
                if (entry.IsDirectory)
                {
                    node.Nodes.Add(MakeNode(entry.Name, NodeKind.Folder, entry.FullPath, "folder"));
                }
                else
                {
                    var tip = entry.LastWriteTime is { } t
                        ? $"{entry.FullPath}\n{FormatSize(entry.Size)}  {t:yyyy/MM/dd HH:mm}"
                        : entry.FullPath;
                    node.Nodes.Add(MakeNode(entry.Name, NodeKind.File, entry.FullPath, _icons.ForFile(entry.Name), tip));
                }
            }
            _remoteTree.EndUpdate();
            ReExpand(node, expanded);
        }
        catch (Exception ex)
        {
            if (node.TreeView is null) return;
            node.Nodes.Clear();
            node.Nodes.Add(MakePlaceholder("（読み込みエラー）"));
            node.Collapse();
            Log($"一覧の取得に失敗: {path} - {Describe(ex)}");
        }
    }

    // ================================================================ 更新

    private static HashSet<string> ExpandedChildPaths(TreeNode node) =>
        node.Nodes.Cast<TreeNode>()
            .Where(n => n.IsExpanded && Data(n)?.Kind != NodeKind.Placeholder)
            .Select(n => Data(n)!.Path)
            .ToHashSet(StringComparer.Ordinal);

    private static void ReExpand(TreeNode node, HashSet<string> paths)
    {
        if (paths.Count == 0) return;
        foreach (TreeNode child in node.Nodes)
        {
            if (Data(child) is { } d && paths.Contains(d.Path)) child.Expand();
        }
    }

    /// <summary>ノード（ファイルなら親フォルダ）の中身を読み直す。</summary>
    private async Task RefreshNodeAsync(TreeView tree, TreeNode? node)
    {
        node = ContainerOf(node);
        if (node is null) return;
        if (HasPlaceholder(node))
        {
            node.Expand();
            return;
        }
        if (tree == _localTree) LoadLocalChildren(node);
        else await LoadRemoteChildrenAsync(node);
        node.Expand();
    }

    private async Task RefreshAllAsync()
    {
        foreach (TreeNode root in _localTree.Nodes)
        {
            if (!HasPlaceholder(root)) LoadLocalChildren(root);
        }
        foreach (TreeNode root in _remoteTree.Nodes)
        {
            if (!HasPlaceholder(root)) await LoadRemoteChildrenAsync(root);
        }
    }

    // ================================================================ 接続

    private async Task ConnectAsync()
    {
        if (_busy) return;
        ConnectionProfile? retry = null;
        string? prompt = null;

        while (true)
        {
            ConnectionProfile profile;
            using (var dlg = new ConnectionDialog(_settings, prompt))
            {
                if (retry is not null) dlg.Prefill(retry);
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                profile = dlg.Result;
            }

            Disconnect();
            var session = new ScpSession(profile, VerifyHostKey);
            SetBusy(true, $"{profile.Key} に接続しています...");
            Log($"接続中: {profile.Key}（{(profile.AuthMethod == AuthMethod.PrivateKey ? "鍵: " + profile.KeyPath : "パスワード認証")}）");
            try
            {
                await Task.Run(session.Connect);
            }
            catch (SshPassPhraseNullOrEmptyException)
            {
                session.Dispose();
                SetBusy(false);
                Log("鍵ファイルにパスフレーズが必要です。");
                retry = profile;
                prompt = "この鍵ファイルはパスフレーズで保護されています。パスフレーズを入力してください。";
                continue;
            }
            catch (Exception ex)
            {
                var message = session.HostKeyRejected ? "ホスト鍵が信頼されなかったため接続を中止しました。" : Describe(ex);
                session.Dispose();
                SetBusy(false);
                Log("接続失敗: " + message);
                MessageBox.Show(this, message, "接続エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
                retry = profile;
                prompt = null;
                continue;
            }

            SetBusy(false);
            _session = session;
            _settings.Upsert(profile);
            _settings.Save();
            Log($"接続しました: {profile.Key}（一覧取得: {(session.UsesSftp ? "SFTP" : "シェルコマンド")}、転送: SCP）");
            Text = $"WindowsSCP - {profile.Key}";
            InitRemoteTree();
            UpdateUiState();
            return;
        }
    }

    private void Disconnect()
    {
        if (_session is null) return;
        _session.Dispose();
        _session = null;
        ShowRemoteHint();
        Text = "WindowsSCP";
        Log("切断しました。");
        UpdateUiState();
    }

    /// <summary>ホスト鍵の確認（バックグラウンドスレッドから呼ばれる）。</summary>
    private bool VerifyHostKey(HostKeyInfo info) => Invoke<bool>(() => VerifyHostKeyOnUi(info));

    private bool VerifyHostKeyOnUi(HostKeyInfo info)
    {
        var key = $"[{info.Host}]:{info.Port}";
        if (_settings.TrustedHostKeys.TryGetValue(key, out var saved))
        {
            if (saved == info.Fingerprint) return true;
            var changed = MessageBox.Show(this,
                $"警告: {info.Host} のホスト鍵が以前と異なります！\n\n" +
                $"以前: {saved}\n今回: {info.Fingerprint} ({info.KeyType})\n\n" +
                "サーバーの再構築などで鍵が変わった可能性もありますが、なりすまし（中間者攻撃）の恐れがあります。\n" +
                "新しい鍵を信頼して接続を続けますか？",
                "ホスト鍵の不一致", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (changed != DialogResult.Yes) return false;
        }
        else
        {
            var answer = MessageBox.Show(this,
                $"初めて接続するホストです: {info.Host}:{info.Port}\n\n" +
                $"鍵の種類: {info.KeyType}\nフィンガープリント: {info.Fingerprint}\n\n" +
                "このホストを信頼して接続しますか？（次回から確認しません）",
                "ホスト鍵の確認", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return false;
        }
        _settings.TrustedHostKeys[key] = info.Fingerprint;
        _settings.Save();
        return true;
    }

    private static string Describe(Exception ex) => ex switch
    {
        SshAuthenticationException => "認証に失敗しました。ユーザー ID・パスワード、または鍵ファイルを確認してください。",
        SshPassPhraseNullOrEmptyException => "鍵ファイルにパスフレーズが必要です。",
        SocketException se => $"ホストに接続できません（{se.Message}）。",
        SshOperationTimeoutException => "接続がタイムアウトしました。",
        ScpException se => "SCP エラー: " + se.Message,
        SftpPermissionDeniedException => "アクセスが拒否されました（権限がありません）。",
        SftpPathNotFoundException => "パスが見つかりません。",
        AggregateException { InnerException: { } inner } => Describe(inner),
        _ => ex.Message,
    };

    // ================================================================ 転送

    private void Upload_Click()
    {
        var src = Data(_localTree.SelectedNode);
        var dst = ContainerOf(_remoteTree.SelectedNode) ?? (_remoteTree.Nodes.Count > 0 ? _remoteTree.Nodes[0] : null);
        if (src is null || src.Kind is not (NodeKind.File or NodeKind.Folder) || dst is null) return;
        _ = UploadAsync(new[] { src.Path }, dst);
    }

    private void Download_Click()
    {
        var src = Data(_remoteTree.SelectedNode);
        var dst = ContainerOf(_localTree.SelectedNode);
        if (src is null || src.Kind is not (NodeKind.File or NodeKind.Folder)) return;
        if (dst is null)
        {
            MessageBox.Show(this, "ダウンロード先のローカルフォルダを左側のツリーで選択してください。", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _ = DownloadAsync(new[] { new RemoteItem(src.Path, src.Kind == NodeKind.Folder) }, dst);
    }

    private async Task UploadAsync(IReadOnlyList<string> localPaths, TreeNode remoteDirNode)
    {
        var session = _session;
        if (session is null || _busy) return;
        var remoteDir = Data(remoteDirNode)!.Path;

        var names = localPaths.Select(p => Path.GetFileName(p.TrimEnd('\\', '/'))).ToList();
        if (names.Any(string.IsNullOrEmpty)) return;

        SetBusy(true, "転送先を確認しています...");
        List<string> existing;
        try
        {
            existing = await Task.Run(() => names.Where(n => session.Exists(RemotePath.Combine(remoteDir, n))).ToList());
        }
        catch (Exception ex)
        {
            SetBusy(false);
            Log("転送先の確認に失敗: " + Describe(ex));
            return;
        }
        SetBusy(false);
        if (!ConfirmOverwrite(existing, remoteDir)) return;

        var label = localPaths.Count == 1 ? localPaths[0] : $"{localPaths.Count} 項目";
        var ok = await RunTransferAsync($"アップロード: {label} → {remoteDir}",
            (progress, ct) => session.Upload(localPaths, remoteDir, progress, ct));
        if (session == _session && remoteDirNode.TreeView is not null)
        {
            await RefreshNodeAsync(_remoteTree, remoteDirNode);
            if (ok) SelectChild(remoteDirNode, names[0]);
        }
    }

    private async Task DownloadAsync(IReadOnlyList<RemoteItem> items, TreeNode localDirNode)
    {
        var session = _session;
        if (session is null || _busy) return;
        var localDir = Data(localDirNode)!.Path;
        var existing = items
            .Select(i => RemotePath.GetName(i.Path))
            .Where(n => File.Exists(Path.Combine(localDir, n)) || Directory.Exists(Path.Combine(localDir, n)))
            .ToList();
        if (!ConfirmOverwrite(existing, localDir)) return;

        var label = items.Count == 1 ? items[0].Path : $"{items.Count} 項目";
        var ok = await RunTransferAsync($"ダウンロード: {label} → {localDir}",
            (progress, ct) => session.Download(items, localDir, progress, ct));
        if (localDirNode.TreeView is not null)
        {
            await RefreshNodeAsync(_localTree, localDirNode);
            if (ok) SelectChild(localDirNode, RemotePath.GetName(items[0].Path));
        }
    }

    private void SelectChild(TreeNode parent, string name)
    {
        foreach (TreeNode child in parent.Nodes)
        {
            if (child.Text == name)
            {
                child.TreeView!.SelectedNode = child;
                child.EnsureVisible();
                return;
            }
        }
    }

    private bool ConfirmOverwrite(List<string> existing, string targetDir)
    {
        if (existing.Count == 0) return true;
        var list = string.Join("\n", existing.Take(10).Select(n => "  ・" + n));
        if (existing.Count > 10) list += $"\n  ...ほか {existing.Count - 10} 件";
        return MessageBox.Show(this,
            $"転送先「{targetDir}」に同じ名前の項目があります。\n\n{list}\n\n上書きしますか？（フォルダの場合は中身を上書き・追加します）",
            "上書きの確認", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private async Task<bool> RunTransferAsync(string description,
        Func<IProgress<TransferProgress>, CancellationToken, TransferResult> work)
    {
        _transferCts = new CancellationTokenSource();
        var ct = _transferCts.Token;
        SetBusy(true, description, transferring: true);
        Log(description);
        var progress = new Progress<TransferProgress>(ShowProgress);
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await Task.Run(() => work(progress, ct), ct);
            var secs = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            Log($"完了: {result.Files} ファイル / {FormatSize(result.Bytes)}（{clock.Elapsed:mm\\:ss}、{FormatSize((long)(result.Bytes / secs))}/秒）");
            _statusLabel.Text = $"完了: {result.Files} ファイル / {FormatSize(result.Bytes)}";
            return true;
        }
        catch (OperationCanceledException)
        {
            Log("転送を中止しました。");
            _statusLabel.Text = "中止しました";
            return false;
        }
        catch (Exception ex)
        {
            var message = Describe(ex);
            Log("転送エラー: " + message);
            _statusLabel.Text = "エラー";
            MessageBox.Show(this, message, "転送エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            _transferCts.Dispose();
            _transferCts = null;
            SetBusy(false, keepStatus: true);
        }
    }

    private void ShowProgress(TransferProgress p)
    {
        if (!_busy) return;
        int value = p.BytesTotal > 0
            ? (int)Math.Min(1000, p.BytesDone * 1000 / p.BytesTotal)
            : p.FilesTotal > 0 ? p.FilesDone * 1000 / p.FilesTotal : 0;
        _progressBar.Value = Math.Clamp(value, 0, 1000);
        var file = string.IsNullOrEmpty(p.CurrentFile) ? "" : "  " + p.CurrentFile;
        _statusLabel.Text = $"{p.FilesDone}/{p.FilesTotal} ファイル  {FormatSize(p.BytesDone)} / {FormatSize(p.BytesTotal)}{file}";
    }

    // ================================================================ ドラッグ＆ドロップ

    private void Tree_ItemDrag(object? sender, ItemDragEventArgs e)
    {
        var tree = (TreeView)sender!;
        if (_busy || e.Item is not TreeNode node || Data(node) is not { } data) return;
        if (data.Kind is not (NodeKind.File or NodeKind.Folder)) return;
        bool fromRemote = tree == _remoteTree;
        if (_session is null) return; // 未接続ならどちらの方向にも転送できない

        tree.SelectedNode = node;
        _dragPayload = new DragPayload(fromRemote, data.Path, data.Kind);
        try
        {
            var obj = new DataObject();
            obj.SetData(DragFormat, "1");
            tree.DoDragDrop(obj, DragDropEffects.Copy);
        }
        finally
        {
            _dragPayload = null;
            SetDropHighlight(null);
        }
    }

    private void Tree_DragOver(object? sender, DragEventArgs e)
    {
        var tree = (TreeView)sender!;
        bool toRemote = tree == _remoteTree;
        bool accept = !_busy && _session is not null && (
            (_dragPayload is not null && _dragPayload.FromRemote != toRemote) ||
            (_dragPayload is null && toRemote && e.Data?.GetDataPresent(DataFormats.FileDrop) == true));

        var pt = tree.PointToClient(new Point(e.X, e.Y));
        ScrollWhileDragging(tree, pt);

        TreeNode? target = null;
        if (accept)
        {
            var hit = tree.GetNodeAt(pt);
            AutoExpand(hit);
            target = hit is null
                ? (toRemote ? ContainerOf(tree.SelectedNode) ?? (tree.Nodes.Count > 0 ? tree.Nodes[0] : null) : ContainerOf(tree.SelectedNode))
                : ContainerOf(hit);
        }
        SetDropHighlight(target);
        e.Effect = target is not null ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void Tree_DragDrop(object? sender, DragEventArgs e)
    {
        var tree = (TreeView)sender!;
        var target = _dropHighlight;
        var payload = _dragPayload;
        SetDropHighlight(null);
        if (target is null || target.TreeView != tree) return;

        if (payload is not null)
        {
            if (payload.FromRemote)
                _ = DownloadAsync(new[] { new RemoteItem(payload.Path, payload.Kind == NodeKind.Folder) }, target);
            else
                _ = UploadAsync(new[] { payload.Path }, target);
        }
        else if (tree == _remoteTree && e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            // エクスプローラーからのドロップ
            _ = UploadAsync(files, target);
        }
    }

    private void SetDropHighlight(TreeNode? node)
    {
        if (_dropHighlight == node) return;
        if (_dropHighlight is not null)
        {
            _dropHighlight.BackColor = Color.Empty;
            _dropHighlight.ForeColor = Color.Empty;
        }
        _dropHighlight = node;
        if (node is not null)
        {
            node.BackColor = SystemColors.Highlight;
            node.ForeColor = SystemColors.HighlightText;
        }
    }

    private void AutoExpand(TreeNode? node)
    {
        if (node != _hoverNode)
        {
            _hoverNode = node;
            _hoverSince = Environment.TickCount64;
            return;
        }
        if (node is not null && !node.IsExpanded && Data(node) is { } d && IsContainer(d.Kind)
            && Environment.TickCount64 - _hoverSince > 800)
        {
            node.Expand();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private static void ScrollWhileDragging(TreeView tree, Point pt)
    {
        const int WM_VSCROLL = 0x115, SB_LINEUP = 0, SB_LINEDOWN = 1;
        int edge = tree.ItemHeight;
        if (pt.Y < edge) SendMessage(tree.Handle, WM_VSCROLL, SB_LINEUP, IntPtr.Zero);
        else if (pt.Y > tree.ClientSize.Height - edge) SendMessage(tree.Handle, WM_VSCROLL, SB_LINEDOWN, IntPtr.Zero);
    }

    // ================================================================ フォルダ作成・削除

    private async Task NewFolderAsync(bool remote)
    {
        var tree = remote ? _remoteTree : _localTree;
        var parent = ContainerOf(tree.SelectedNode);
        if (parent is null || _busy) return;
        var name = Prompt("新しいフォルダ", "フォルダ名を入力してください:", "新しいフォルダ");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var parentPath = Data(parent)!.Path;
        try
        {
            if (remote)
            {
                var session = _session!;
                await Task.Run(() => session.CreateDirectory(RemotePath.Combine(parentPath, name)));
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(parentPath, name));
            }
            Log($"フォルダを作成: {name}（{parentPath}）");
            await RefreshNodeAsync(tree, parent);
            SelectChild(parent, name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Describe(ex), "フォルダ作成エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task DeleteAsync(bool remote)
    {
        var tree = remote ? _remoteTree : _localTree;
        var node = tree.SelectedNode;
        var data = Data(node);
        if (node is null || data is null || data.Kind is not (NodeKind.File or NodeKind.Folder) || _busy) return;
        if (remote && _session is null) return;

        var where = remote ? "リモートから完全に削除" : "ごみ箱に移動";
        var what = data.Kind == NodeKind.Folder ? "フォルダとその中身すべて" : "ファイル";
        if (MessageBox.Show(this, $"{what}を{where}します。よろしいですか？\n\n{data.Path}", "削除の確認",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        var parent = node.Parent;
        try
        {
            if (remote)
            {
                var session = _session!;
                SetBusy(true, "削除しています...");
                await Task.Run(() => session.Delete(data.Path, data.Kind == NodeKind.Folder));
            }
            else if (data.Kind == NodeKind.Folder)
            {
                FileSystem.DeleteDirectory(data.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            else
            {
                FileSystem.DeleteFile(data.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            Log("削除: " + data.Path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Describe(ex), "削除エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (remote) SetBusy(false);
        }
        if (parent is not null) await RefreshNodeAsync(tree, parent);
    }

    private void OpenInExplorer()
    {
        var data = Data(_localTree.SelectedNode);
        if (data is null || data.Kind == NodeKind.Placeholder) return;
        var args = data.Kind == NodeKind.File ? $"/select,\"{data.Path}\"" : $"\"{data.Path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }

    private string? Prompt(string title, string message, string defaultValue)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            Font = Font,
            AutoScaleMode = AutoScaleMode.Font,
            ClientSize = new Size(380, 120),
        };
        var label = new Label { Text = message, Left = 12, Top = 12, AutoSize = true };
        var box = new TextBox { Text = defaultValue, Left = 12, Top = 38, Width = 356 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 192, Top = 78, Width = 85 };
        var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, Left = 283, Top = 78, Width = 85 };
        form.Controls.AddRange(new Control[] { label, box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.Shown += (_, _) => box.SelectAll();
        return form.ShowDialog(this) == DialogResult.OK ? box.Text : null;
    }

    // ================================================================ 状態表示

    private void SetBusy(bool busy, string? status = null, bool transferring = false, bool keepStatus = false)
    {
        _busy = busy;
        if (status is not null) _statusLabel.Text = status;
        else if (!busy && !keepStatus) _statusLabel.Text = "準備完了";
        _progressBar.Visible = busy && transferring;
        _progressBar.Value = 0;
        _btnCancel.Visible = busy && transferring;
        _btnCancel.Enabled = true;
        UseWaitCursor = busy && !transferring;
        UpdateUiState();
    }

    private void UpdateUiState()
    {
        bool connected = _session is not null;
        _btnConnect.Enabled = !_busy;
        _btnDisconnect.Enabled = connected && !_busy;
        _lblConnection.Text = connected
            ? $"接続中: {_session!.Profile.Key}"
            : "未接続";

        var local = Data(_localTree.SelectedNode);
        var remote = Data(_remoteTree.SelectedNode);
        _btnUpload.Enabled = connected && !_busy && local?.Kind is NodeKind.File or NodeKind.Folder;
        _btnDownload.Enabled = connected && !_busy && remote?.Kind is NodeKind.File or NodeKind.Folder;

        _localPathLabel.Text = local is null || local.Kind == NodeKind.Placeholder ? "" : local.Path;
        _remotePathLabel.Text = remote is null || remote.Kind == NodeKind.Placeholder ? "" : remote.Path;
    }

    private void Log(string message)
    {
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}\r\n");
    }
}


