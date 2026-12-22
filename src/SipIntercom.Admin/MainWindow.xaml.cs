using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using Microsoft.Win32;
using SipIntercom.Core;
using SipIntercom.Core.Provisioning;

namespace SipIntercom.Admin;

public partial class MainWindow : Window
{
    /// <summary>The last profile, so the tool opens as it was left.</summary>
    private static readonly string AutoProfilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SipIntercom", "admin-profile.json");

    private readonly ObservableCollection<TabletRow> _tablets = new();
    private CancellationTokenSource? _run;
    private Adb? _adb;

    public MainWindow()
    {
        InitializeComponent();
        Tablets.ItemsSource = _tablets;
        DeviceOwner.Checked += (_, _) => Kiosk.IsEnabled = true;
        DeviceOwner.Unchecked += (_, _) => Kiosk.IsEnabled = false;

        var profile = new SetupProfile();
        try
        {
            if (File.Exists(AutoProfilePath)) profile = SetupProfile.Load(AutoProfilePath);
        }
        catch (Exception ex) when (ex is ConfigException or IOException)
        {
            Write("Letztes Profil konnte nicht gelesen werden: " + ex.Message);
        }
        if (string.IsNullOrWhiteSpace(profile.ApkPath))
        {
            var next = Path.Combine(AppContext.BaseDirectory, "SipIntercom.apk");
            if (File.Exists(next)) profile.ApkPath = next;
        }
        Show(profile);
        Write("Bereit. Tablets eintragen und „Alle einrichten“ drücken.");
    }

    // ------------------------------------------------------------------ profile <-> controls

    private void Show(SetupProfile p)
    {
        ApkPath.Text = p.ApkPath ?? "";
        Server.Text = p.Server;
        Port.Text = p.Port.ToString();
        LocalPort.Text = p.LocalPort.ToString();
        Transport.SelectedIndex = p.Transport == SipTransportKind.Tcp ? 1 : 0;
        RegisterExpiry.Text = p.RegisterExpirySeconds.ToString();
        KeepAlive.Text = p.KeepAliveSeconds.ToString();
        ToneDuration.Text = p.ToneDurationMs.ToString();
        TonePause.Text = p.TonePauseMs.ToString();
        UpdateInterval.Text = p.UpdateCheckIntervalHours.ToString();
        RingtoneFile.Text = p.RingtoneFile ?? "";
        StartOnBoot.IsChecked = p.StartOnBoot;
        RestartTime.Text = p.RestartTime ?? "";
        DndEnabled.IsChecked = p.DndEnabled;
        SetClock.IsChecked = p.SetClock;
        NtpServer.Text = p.NtpServer ?? "";
        DndSchedule.Text = p.DndSchedule ?? "";
        DndMode.SelectedIndex = p.DndMode == DoNotDisturbMode.Reject ? 1 : 0;
        Verbose.IsChecked = p.Verbose;
        SipMessages.IsChecked = p.SipMessages;
        DoorStations.Text = p.DoorStations.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        DtmfCode.Text = p.DtmfCode;
        DtmfMode.SelectedIndex = p.DtmfMode == Core.DtmfMode.Info ? 1 : 0;
        UpdateSource.Text = p.UpdateSource ?? "";
        AdminPin.Password = p.AdminPin ?? "";
        AdminPinText.Text = p.AdminPin ?? "";
        LockValues.IsChecked = p.LockValues;
        HideSettings.IsChecked = p.HideSettings;
        DeviceOwner.IsChecked = p.DeviceOwner;
        Kiosk.IsChecked = p.Kiosk;
        Kiosk.IsEnabled = p.DeviceOwner;

        _tablets.Clear();
        foreach (var t in p.Tablets) _tablets.Add(TabletRow.From(t));
    }

    private SetupProfile Read()
    {
        Tablets.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        return new SetupProfile
        {
            ApkPath = string.IsNullOrWhiteSpace(ApkPath.Text) ? null : ApkPath.Text.Trim(),
            Server = Server.Text.Trim(),
            Port = int.TryParse(Port.Text.Trim(), out var port) ? port : 0,
            LocalPort = Number(LocalPort),
            Transport = Transport.SelectedIndex == 1 ? SipTransportKind.Tcp : SipTransportKind.Udp,
            RegisterExpirySeconds = Number(RegisterExpiry),
            KeepAliveSeconds = Number(KeepAlive),
            ToneDurationMs = Number(ToneDuration),
            TonePauseMs = Number(TonePause),
            UpdateCheckIntervalHours = Number(UpdateInterval),
            RingtoneFile = string.IsNullOrWhiteSpace(RingtoneFile.Text) ? null : RingtoneFile.Text.Trim(),
            StartOnBoot = StartOnBoot.IsChecked == true,
            RestartTime = RestartTime.Text.Trim(),
            DndEnabled = DndEnabled.IsChecked == true,
            SetClock = SetClock.IsChecked == true,
            NtpServer = string.IsNullOrWhiteSpace(NtpServer.Text) ? null : NtpServer.Text.Trim(),
            DndSchedule = string.IsNullOrWhiteSpace(DndSchedule.Text) ? null : DndSchedule.Text.Trim(),
            DndMode = DndMode.SelectedIndex == 1 ? DoNotDisturbMode.Reject : DoNotDisturbMode.Silent,
            Verbose = Verbose.IsChecked == true,
            SipMessages = SipMessages.IsChecked == true,
            DoorStations = DoorStations.Text.Replace("\r\n", "\n"),
            DtmfCode = DtmfCode.Text.Trim(),
            DtmfMode = DtmfMode.SelectedIndex == 1 ? Core.DtmfMode.Info : Core.DtmfMode.Rfc2833,
            UpdateSource = string.IsNullOrWhiteSpace(UpdateSource.Text) ? null : UpdateSource.Text.Trim(),
            AdminPin = string.IsNullOrWhiteSpace(CurrentPin) ? null : CurrentPin.Trim(),
            LockValues = LockValues.IsChecked == true,
            HideSettings = HideSettings.IsChecked == true,
            DeviceOwner = DeviceOwner.IsChecked == true,
            Kiosk = DeviceOwner.IsChecked == true && Kiosk.IsChecked == true,
            Tablets = _tablets.Where(t => !string.IsNullOrWhiteSpace(t.Address)).Select(t => t.ToEntry()).ToList(),
        };
    }

    /// <summary>A number field; -1 if it is not a number, so the check reports it.</summary>
    private static int Number(System.Windows.Controls.TextBox box) => int.TryParse(box.Text.Trim(), out var value) ? value : -1;

    private string CurrentPin => ShowPin.IsChecked == true ? AdminPinText.Text : AdminPin.Password;

    private void OnShowPin(object sender, RoutedEventArgs e)
    {
        if (ShowPin.IsChecked == true)
        {
            AdminPinText.Text = AdminPin.Password;
            AdminPinText.Visibility = Visibility.Visible;
            AdminPin.Visibility = Visibility.Collapsed;
        }
        else
        {
            AdminPin.Password = AdminPinText.Text;
            AdminPin.Visibility = Visibility.Visible;
            AdminPinText.Visibility = Visibility.Collapsed;
        }
    }

    private void SaveAuto()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AutoProfilePath)!);
            Read().Save(AutoProfilePath);
        }
        catch (IOException ex)
        {
            Write("Profil konnte nicht gespeichert werden: " + ex.Message);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _run?.Cancel();
        SaveAuto();
    }

    private void OnBrowseApk(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Android-App (*.apk)|*.apk", FileName = ApkPath.Text };
        if (dialog.ShowDialog(this) == true) ApkPath.Text = dialog.FileName;
    }

    private void OnLoadProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Profil (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Show(SetupProfile.Load(dialog.FileName));
            Write("Profil geladen: " + dialog.FileName);
        }
        catch (Exception ex) when (ex is ConfigException or IOException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSaveProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Profil (*.json)|*.json", FileName = "tablets.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Read().Save(dialog.FileName);
            Write("Profil gespeichert: " + dialog.FileName + " (enthält Passwörter und PIN im Klartext)");
        }
        catch (IOException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ set-up

    private void OnRunSelected(object sender, RoutedEventArgs e) =>
        _ = RunAsync(Tablets.SelectedItems.OfType<TabletRow>().ToList());

    private void OnRunAll(object sender, RoutedEventArgs e) => _ = RunAsync(_tablets.ToList());

    private void OnCancel(object sender, RoutedEventArgs e) => _run?.Cancel();

    /// <summary>How many tablets are handled at the same time.</summary>
    private const int Parallel = 4;

    private async Task RunAsync(List<TabletRow> rows)
    {
        rows = rows.Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "Bitte zuerst Tablets eintragen bzw. auswählen.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var profile = Read();
        // Check all settings before connecting anywhere.
        try
        {
            if (profile.ApkPath != null && !File.Exists(profile.ApkPath))
            {
                throw new ConfigException("APK nicht gefunden: " + profile.ApkPath);
            }
            foreach (var row in rows)
            {
                try
                {
                    profile.BuildConfig(row.ToEntry());
                }
                catch (ConfigException ex)
                {
                    throw new ConfigException($"{row.Address}: {ex.Message}");
                }
            }
        }
        catch (ConfigException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveAuto();

        int ok = 0;
        await ForEachTabletAsync(rows, "läuft …", async (provisioner, row, ct) =>
        {
            row.Status = await provisioner.RunAsync(profile, row.ToEntry(), ct);
            Interlocked.Increment(ref ok);
        });
        Write($"Fertig: {ok} von {rows.Count} Tablets eingerichtet.");
    }

    /// <summary>A right click selects the row under the mouse, unless it is part of the selection already.</summary>
    private void OnTabletRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var element = e.OriginalSource as DependencyObject;
        while (element != null && element is not System.Windows.Controls.DataGridRow)
        {
            element = System.Windows.Media.VisualTreeHelper.GetParent(element);
        }
        if (element is System.Windows.Controls.DataGridRow { Item: TabletRow row } && !Tablets.SelectedItems.Contains(row))
        {
            Tablets.SelectedItems.Clear();
            Tablets.SelectedItem = row;
        }
    }

    private void OnQuickStatus(object sender, RoutedEventArgs e) => _ = DiagnoseAsync(collect: false);

    private void OnVersionsAll(object sender, RoutedEventArgs e) => _ = QueryVersionsAsync(_tablets.ToList());

    private void OnVersionsSelected(object sender, RoutedEventArgs e) =>
        _ = QueryVersionsAsync(Tablets.SelectedItems.OfType<TabletRow>().ToList());

    /// <summary>Reads the installed app version of each tablet into the list's "Version" column.</summary>
    private async Task QueryVersionsAsync(List<TabletRow> rows)
    {
        Tablets.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        rows = rows.Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0) return;
        await ForEachTabletAsync(rows, "Version …", async (provisioner, row, ct) =>
        {
            var version = await provisioner.QueryVersionAsync(row.ToEntry(), ct);
            row.Version = version ?? "–";
            row.Status = version == null ? "App nicht installiert" : "Version " + version;
        });
        var versions = rows.Where(r => r.Version is { Length: > 1 }).GroupBy(r => r.Version).OrderBy(g => g.Key).ToList();
        if (versions.Count > 0)
        {
            Write("Versionen: " + string.Join(", ", versions.Select(g => $"{g.Key} ({g.Count()}×)")));
        }
    }

    /// <summary>
    /// Changes one thing on the selected tablets at once. The profile stays as it is, so the next "Einrichten"
    /// puts its values back.
    /// </summary>
    private async void OnQuickChange(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem { Tag: string tag } item
            || !Enum.TryParse<QuickChange>(tag, out var change))
        {
            return;
        }
        Tablets.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        var rows = Tablets.SelectedItems.OfType<TabletRow>().Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "Bitte zuerst ein Tablet auswählen.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (change == QuickChange.RebootDevice
            && MessageBox.Show(this, $"{rows.Count} Tablet(s) jetzt neu starten?", Title, MessageBoxButton.YesNo,
                   MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var label = item.Header?.ToString() ?? tag;
        await ForEachTabletAsync(rows, label + " …", async (provisioner, row, ct) =>
        {
            row.Status = await provisioner.ApplyQuickChangeAsync(row.ToEntry(), change, ct);
        });
    }

    private void OnStatus(object sender, RoutedEventArgs e) => _ = DiagnoseAsync(collect: false);

    private void OnDiagnostics(object sender, RoutedEventArgs e) => _ = DiagnoseAsync(collect: true);

    /// <summary>Remote diagnosis of the selected tablets (all, if none is selected).</summary>
    private async Task DiagnoseAsync(bool collect)
    {
        Tablets.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        var rows = Tablets.SelectedItems.OfType<TabletRow>().Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0) rows = _tablets.Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0) return;

        var parts = DiagnosticsParts.None;
        if (FetchStatus.IsChecked == true) parts |= DiagnosticsParts.Status;
        if (FetchAppLogs.IsChecked == true) parts |= DiagnosticsParts.AppLogs;
        if (FetchSystemLog.IsChecked == true) parts |= DiagnosticsParts.SystemLog;
        if (FetchScreenshot.IsChecked == true) parts |= DiagnosticsParts.Screenshot;
        if (collect && parts == DiagnosticsParts.None)
        {
            MessageBox.Show(this, "Bitte mindestens eines auswählen, das geholt werden soll.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SipIntercom-Diagnose",
            DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));

        await ForEachTabletAsync(rows, collect ? "Logs werden geholt …" : "Abfrage …", async (provisioner, row, ct) =>
        {
            if (collect)
            {
                var folder = Path.Combine(root, row.Address.Replace(':', '_'));
                var files = await provisioner.CollectDiagnosticsAsync(row.ToEntry(), folder, parts, ct);
                provisioner.Log($"{files.Count} Dateien in {folder}");
                row.Status = "Logs geholt";
            }
            else
            {
                var status = await provisioner.QueryStatusAsync(row.ToEntry(), ct);
                foreach (var line in status.Split('\n')) provisioner.Log(line.TrimEnd());
                row.Status = StatusSummary(status);
                var versionLine = status.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Version: ", StringComparison.Ordinal));
                if (versionLine != null) row.Version = versionLine["Version: ".Length..].Split(' ')[0];
            }
        });

        if (collect && Directory.Exists(root))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", root) { UseShellExecute = true });
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> for the tablets, <see cref="Parallel"/> at a time. Every log line starts with
    /// the tablet's address, errors end up in its status.
    /// </summary>
    private async Task ForEachTabletAsync(List<TabletRow> rows, string busyText,
        Func<TabletProvisioner, TabletRow, CancellationToken, Task> work)
    {
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        SetBusy(true);
        try
        {
            _adb ??= await GetAdbAsync(ct);
            if (_adb is not { } adb) return;
            await adb.StartServerAsync(ct);
            Write("");

            foreach (var row in rows) row.Status = "wartet";
            await System.Threading.Tasks.Parallel.ForEachAsync(rows,
                new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct },
                async (row, token) =>
                {
                    var name = row.Address.Trim();
                    var provisioner = new TabletProvisioner(adb.RunAsync, line => Write($"[{name}] {line}"));
                    await Dispatcher.InvokeAsync(() => row.Status = busyText);
                    try
                    {
                        await work(provisioner, row, token);
                    }
                    catch (Exception ex) when (ex is ProvisioningException or ConfigException or IOException)
                    {
                        row.Status = "Fehler";
                        Write($"[{name}] FEHLER: {ex.Message}");
                    }
                    Write($"[{name}] {row.Status}");
                });
        }
        catch (OperationCanceledException)
        {
            Write("Abgebrochen.");
            foreach (var row in rows.Where(r => r.Status is "wartet" || r.Status == busyText)) row.Status = "Abgebrochen";
        }
        catch (Exception ex)
        {
            Write("FEHLER: " + ex.Message);
        }
        finally
        {
            SetBusy(false);
            _run.Dispose();
            _run = null;
        }
    }

    /// <summary>Short state for the list: the registration line of the status.</summary>
    private static string StatusSummary(string status)
    {
        foreach (var line in status.Split('\n'))
        {
            if (line.StartsWith("Anmeldung: ", StringComparison.Ordinal)) return line["Anmeldung: ".Length..].Trim();
            if (line.StartsWith("Dienst: läuft nicht", StringComparison.Ordinal)) return "Dienst läuft nicht";
        }
        return status.Split('\n')[0].Trim();
    }

    // ------------------------------------------------------------------ menu

    private void OnShowAdvanced(object sender, RoutedEventArgs e)
    {
        var visibility = ShowAdvanced.IsChecked ? Visibility.Visible : Visibility.Collapsed;
        AdvancedGroup.Visibility = visibility;
        DiagnosticsGroup.Visibility = visibility;
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    /// <summary>Writes policy.json, a .reg file and an appsettings.json for the Windows app.</summary>
    private void OnWindowsFiles(object sender, RoutedEventArgs e)
    {
        WindowsFiles files;
        try
        {
            files = Read().BuildWindowsFiles();
        }
        catch (ConfigException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new OpenFolderDialog { Title = "Ordner für die Windows-Vorgaben" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var folder = dialog.FolderName;
            var utf8 = new System.Text.UTF8Encoding(false);
            File.WriteAllText(Path.Combine(folder, ConfigPolicy.FileName), files.PolicyJson, utf8);
            File.WriteAllText(Path.Combine(folder, "SipIntercom-Vorgaben.reg"), files.RegFile, System.Text.Encoding.Unicode);
            File.WriteAllText(Path.Combine(folder, ConfigStore.FileName), files.AppSettingsJson, utf8);
            Write($"Windows-Vorgaben in {folder}:");
            Write($"  {ConfigPolicy.FileName}: nach %ProgramData%\\SipIntercom kopieren (gilt für alle Benutzer des PCs)");
            Write("  SipIntercom-Vorgaben.reg: dasselbe für HKLM\\Software\\Policies\\SipIntercom (reg import oder GPO)");
            Write($"  {ConfigStore.FileName}: Vorlage für %APPDATA%\\SipIntercom; Nebenstelle und Passwort fragt die Einrichtung");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Appends the Windows settings to SipIntercom.exe in a folder from the release (or the update folder) and
    /// fixes version.json, so that every copy of the exe knows the PBX and the update source, updates included.
    /// </summary>
    private void OnStampExe(object sender, RoutedEventArgs e)
    {
        WindowsFiles files;
        try
        {
            files = Read().BuildWindowsFiles();
        }
        catch (ConfigException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Ordner mit SipIntercom.exe und version.json aus dem Release (z. B. der Update-Ordner)",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var version = EmbeddedDefaults.StampUpdateFolder(dialog.FolderName, files.PolicyJson);
            Write($"SipIntercom.exe {version} in {dialog.FolderName} mit Vorgaben versehen, version.json angepasst.");
            Write("  Die EXE kennt jetzt Anlage und Update-Quelle; bei der Einrichtung fehlen nur Nebenstelle und Passwort.");
            Write("  Nach jedem neuen Release wiederholen (die EXE von GitHub enthält keine Vorgaben).");
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task<Adb?> GetAdbAsync(CancellationToken ct)
    {
        var adb = Adb.Find();
        if (adb != null)
        {
            Write("adb: " + adb.Path);
            return adb;
        }

        var answer = MessageBox.Show(this,
            "adb (Android Platform-Tools) wurde nicht gefunden.\n\n" +
            "Soll es jetzt von Google heruntergeladen werden (ca. 7 MB)? Es gelten die Lizenzbedingungen der " +
            "Android SDK Platform-Tools:\n" + Adb.LicenseUrl + "\n\n" +
            "Alternativ adb.exe (mit AdbWinApi.dll) neben SipIntercomAdmin.exe legen.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return null;
        try
        {
            return await Adb.DownloadAsync(Write, ct);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or UnauthorizedAccessException or InvalidDataException)
        {
            Write("Download fehlgeschlagen: " + ex.Message);
            return null;
        }
    }

    private void SetBusy(bool busy)
    {
        RunSelected.IsEnabled = !busy;
        RunAll.IsEnabled = !busy;
        StatusButton.IsEnabled = !busy;
        DiagnosticsButton.IsEnabled = !busy;
        VersionsButton.IsEnabled = !busy;
        QuickMenu.IsEnabled = !busy;
        Cancel.IsEnabled = busy;
        SettingsPanel1.IsEnabled = !busy;
        SettingsPanel2.IsEnabled = !busy;
        Tablets.IsReadOnly = busy;
    }

    private void Write(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Write(line));
            return;
        }
        Log.AppendText((line.Length == 0 ? "" : DateTime.Now.ToString("HH:mm:ss  ") + line) + Environment.NewLine);
        Log.ScrollToEnd();
    }
}

/// <summary>One row of the tablet list.</summary>
public sealed class TabletRow : INotifyPropertyChanged
{
    private string _status = "";

    public string Address { get; set; } = "";
    public string? Note { get; set; }
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string? AuthUsername { get; set; }
    public string? DndSchedule { get; set; }
    public bool? DndShow { get; set; }

    /// <summary>The list's choice for the "Nicht stören" button.</summary>
    public string DndChoice
    {
        get => DndShow switch { true => "anzeigen", false => "ausblenden", _ => "wie alle" };
        set => DndShow = value switch { "anzeigen" => true, "ausblenden" => false, _ => null };
    }

    public string Status
    {
        get => _status;
        set { _status = value; OnChanged(); }
    }

    private string? _version;

    /// <summary>Installed app version, as last read (not saved in the profile).</summary>
    public string? Version
    {
        get => _version;
        set { _version = value; OnChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static TabletRow From(TabletEntry t) => new()
    {
        Address = t.Address, Note = t.Note, Username = t.Username, Password = t.Password, AuthUsername = t.AuthUsername,
        DndSchedule = t.DndSchedule,
        DndShow = t.DndShow,
    };

    public TabletEntry ToEntry() => new()
    {
        Address = Address.Trim(), Note = Note, Username = Username.Trim(), Password = Password,
        AuthUsername = string.IsNullOrWhiteSpace(AuthUsername) ? null : AuthUsername.Trim(),
        DndSchedule = string.IsNullOrWhiteSpace(DndSchedule) ? null : DndSchedule.Trim(),
        DndShow = DndShow,
    };
}
