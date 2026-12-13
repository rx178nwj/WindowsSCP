namespace WindowsSCP;

/// <summary>接続先と認証方式（SSH 鍵 / ID・パスワード）を入力するダイアログ。</summary>
public sealed class ConnectionDialog : Form
{
    private readonly AppSettings _settings;

    private readonly ComboBox _cmbProfiles = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly Button _btnDeleteProfile = new() { Text = "履歴から削除", AutoSize = true };
    private readonly TextBox _txtHost = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _numPort = new() { Minimum = 1, Maximum = 65535, Value = 22, Width = 90 };
    private readonly TextBox _txtUser = new() { Dock = DockStyle.Fill };
    private readonly RadioButton _rbKey = new() { Text = "SSH 鍵ファイル（.ssh）", AutoSize = true, Checked = true };
    private readonly RadioButton _rbPassword = new() { Text = "ID・パスワード", AutoSize = true };
    private readonly ComboBox _cmbKey = new() { DropDownStyle = ComboBoxStyle.DropDown, Dock = DockStyle.Fill };
    private readonly Button _btnBrowse = new() { Text = "参照...", AutoSize = true };
    private readonly TextBox _txtPassphrase = new() { UseSystemPasswordChar = true, Dock = DockStyle.Fill, PlaceholderText = "鍵が暗号化されている場合のみ" };
    private readonly TextBox _txtPassword = new() { UseSystemPasswordChar = true, Dock = DockStyle.Fill };
    private readonly Button _btnOk = new() { Text = "接続", AutoSize = true, MinimumSize = new Size(90, 0) };
    private readonly Button _btnCancel = new() { Text = "キャンセル", AutoSize = true, MinimumSize = new Size(90, 0), DialogResult = DialogResult.Cancel };

    public ConnectionProfile Result { get; private set; } = new();

    public static string SshDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    public ConnectionDialog(AppSettings settings, string? passphrasePrompt = null)
    {
        _settings = settings;

        Text = "接続";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Font;
        Font = SystemFonts.MessageBoxFont ?? Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var table = new TableLayoutPanel
        {
            ColumnCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            MinimumSize = new Size(560, 0),
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var authPanel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        authPanel.Controls.AddRange(new Control[] { _rbKey, _rbPassword });

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0),
        };
        buttons.Controls.AddRange(new Control[] { _btnCancel, _btnOk });

        AddRow(table, "接続履歴", _cmbProfiles, _btnDeleteProfile);
        AddRow(table, "ホスト名 / IP", _txtHost, null);
        AddRow(table, "ポート", _numPort, null);
        AddRow(table, "ユーザー ID", _txtUser, null);
        AddRow(table, "認証方式", authPanel, null);
        AddRow(table, "鍵ファイル", _cmbKey, _btnBrowse);
        AddRow(table, "パスフレーズ", _txtPassphrase, null);
        AddRow(table, "パスワード", _txtPassword, null);
        table.Controls.Add(buttons, 0, table.RowCount);
        table.SetColumnSpan(buttons, 3);
        table.RowCount++;

        Controls.Add(table);
        AcceptButton = _btnOk;
        CancelButton = _btnCancel;

        LoadKeyFiles();
        LoadProfiles();

        _rbKey.CheckedChanged += (_, _) => UpdateAuthUi();
        _rbPassword.CheckedChanged += (_, _) => UpdateAuthUi();
        _cmbProfiles.SelectedIndexChanged += (_, _) => ApplySelectedProfile();
        _btnDeleteProfile.Click += (_, _) => DeleteSelectedProfile();
        _btnBrowse.Click += (_, _) => BrowseKey();
        _btnOk.Click += (_, _) => Accept();

        UpdateAuthUi();

        if (passphrasePrompt is not null)
        {
            Shown += (_, _) =>
            {
                MessageBox.Show(this, passphrasePrompt, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtPassphrase.Focus();
            };
        }
    }

    /// <summary>前回の入力内容（パスワード類を含む）でダイアログを初期化する。</summary>
    public void Prefill(ConnectionProfile p)
    {
        _cmbProfiles.SelectedIndex = 0;
        _txtHost.Text = p.Host;
        _numPort.Value = Math.Clamp(p.Port, 1, 65535);
        _txtUser.Text = p.UserName;
        _rbKey.Checked = p.AuthMethod == AuthMethod.PrivateKey;
        _rbPassword.Checked = p.AuthMethod == AuthMethod.Password;
        _cmbKey.Text = p.KeyPath;
        _txtPassphrase.Text = p.Passphrase;
        _txtPassword.Text = p.Password;
        UpdateAuthUi();
    }

    private static void AddRow(TableLayoutPanel table, string label, Control field, Control? extra)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 6, 12, 6),
        }, 0, row);
        table.Controls.Add(field, 1, row);
        if (extra is not null) table.Controls.Add(extra, 2, row);
    }

    private void LoadKeyFiles()
    {
        _cmbKey.Items.Clear();
        foreach (var path in FindPrivateKeys()) _cmbKey.Items.Add(path);
        if (_cmbKey.Items.Count > 0) _cmbKey.SelectedIndex = 0;
    }

    /// <summary>~/.ssh から秘密鍵らしいファイルを探す（よく使う名前を優先）。</summary>
    public static List<string> FindPrivateKeys()
    {
        var result = new List<string>();
        if (!Directory.Exists(SshDirectory)) return result;
        string[] preferred = { "id_ed25519", "id_ecdsa", "id_rsa" };
        foreach (var file in Directory.EnumerateFiles(SshDirectory))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("known_hosts", StringComparison.OrdinalIgnoreCase)) continue;
            if (name is "config" or "authorized_keys") continue;
            if (LooksLikePrivateKey(file)) result.Add(file);
        }
        return result
            .OrderBy(f => Array.IndexOf(preferred, Path.GetFileName(f)) is var i && i >= 0 ? i : 99)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool LooksLikePrivateKey(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 64 * 1024) return false;
            using var reader = new StreamReader(file);
            var first = reader.ReadLine() ?? "";
            return first.Contains("PRIVATE KEY") || first.StartsWith("PuTTY-User-Key-File");
        }
        catch
        {
            return false;
        }
    }

    private void LoadProfiles()
    {
        _cmbProfiles.Items.Clear();
        _cmbProfiles.Items.Add("（新しい接続）");
        foreach (var p in _settings.Profiles) _cmbProfiles.Items.Add(p);
        _cmbProfiles.SelectedIndex = _settings.Profiles.Count > 0 ? 1 : 0;
        ApplySelectedProfile();
    }

    private void ApplySelectedProfile()
    {
        _btnDeleteProfile.Enabled = _cmbProfiles.SelectedItem is ConnectionProfile;
        if (_cmbProfiles.SelectedItem is not ConnectionProfile p) return;
        _txtHost.Text = p.Host;
        _numPort.Value = Math.Clamp(p.Port, 1, 65535);
        _txtUser.Text = p.UserName;
        _rbKey.Checked = p.AuthMethod == AuthMethod.PrivateKey;
        _rbPassword.Checked = p.AuthMethod == AuthMethod.Password;
        if (!string.IsNullOrEmpty(p.KeyPath)) _cmbKey.Text = p.KeyPath;
        _txtPassphrase.Clear();
        _txtPassword.Clear();
        UpdateAuthUi();
    }

    private void DeleteSelectedProfile()
    {
        if (_cmbProfiles.SelectedItem is not ConnectionProfile p) return;
        _settings.Profiles.RemoveAll(x => x.Key == p.Key);
        _settings.Save();
        LoadProfiles();
    }

    private void UpdateAuthUi()
    {
        bool key = _rbKey.Checked;
        _cmbKey.Enabled = key;
        _btnBrowse.Enabled = key;
        _txtPassphrase.Enabled = key;
        _txtPassword.Enabled = !key;
    }

    private void BrowseKey()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "秘密鍵ファイルを選択",
            InitialDirectory = Directory.Exists(SshDirectory) ? SshDirectory : "",
            Filter = "すべてのファイル (*.*)|*.*|PuTTY 秘密鍵 (*.ppk)|*.ppk|PEM (*.pem;*.key)|*.pem;*.key",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) _cmbKey.Text = dlg.FileName;
    }

    private void Accept()
    {
        string? error = null;
        if (string.IsNullOrWhiteSpace(_txtHost.Text)) error = "ホスト名を入力してください。";
        else if (string.IsNullOrWhiteSpace(_txtUser.Text)) error = "ユーザー ID を入力してください。";
        else if (_rbKey.Checked && !File.Exists(_cmbKey.Text.Trim())) error = "鍵ファイルが見つかりません。";
        else if (_rbPassword.Checked && _txtPassword.Text.Length == 0) error = "パスワードを入力してください。";

        if (error is not null)
        {
            MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Result = new ConnectionProfile
        {
            Host = _txtHost.Text.Trim(),
            Port = (int)_numPort.Value,
            UserName = _txtUser.Text.Trim(),
            AuthMethod = _rbKey.Checked ? AuthMethod.PrivateKey : AuthMethod.Password,
            KeyPath = _rbKey.Checked ? _cmbKey.Text.Trim() : "",
            Passphrase = _rbKey.Checked ? _txtPassphrase.Text : "",
            Password = _rbPassword.Checked ? _txtPassword.Text : "",
        };
        DialogResult = DialogResult.OK;
        Close();
    }
}
