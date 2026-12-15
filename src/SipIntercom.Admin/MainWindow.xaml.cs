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

    private async Task RunAsync(List<TabletRow> rows)
    {
        rows = rows.Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "Bitte zuerst Tablets eintragen bzw. auswählen.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var profile = Read();
        // Check the shared settings once, with the first tablet's extension, before connecting anywhere.
        try
        {
            if (profile.ApkPath != null && !File.Exists(profile.ApkPath))
            {
                throw new ConfigException("APK nicht gefunden: " + profile.ApkPath);
            }
            foreach (var row in rows) profile.BuildConfig(row.ToEntry());
        }
        catch (ConfigException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveAuto();

        _run = new CancellationTokenSource();
        var ct = _run.Token;
        SetBusy(true);
        try
        {
            _adb ??= await GetAdbAsync(ct);
            if (_adb == null) return;
            await _adb.StartServerAsync(ct);

            var provisioner = new TabletProvisioner(_adb.RunAsync, Write);
            int ok = 0;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                row.Status = "läuft …";
                Write("");
                Write($"=== {row.Address} {row.Note} (Nebenstelle {row.Username}) ===");
                try
                {
                    row.Status = await provisioner.RunAsync(profile, row.ToEntry(), ct);
                    ok++;
                }
                catch (Exception ex) when (ex is ProvisioningException or ConfigException)
                {
                    row.Status = "Fehler";
                    Write("FEHLER: " + ex.Message);
                }
                Write(row.Address + ": " + row.Status);
            }
            Write("");
            Write($"Fertig: {ok} von {rows.Count} Tablets eingerichtet.");
        }
        catch (OperationCanceledException)
        {
            Write("Abgebrochen.");
            foreach (var row in rows.Where(r => r.Status == "läuft …")) row.Status = "Abgebrochen";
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

    private void OnStatus(object sender, RoutedEventArgs e) => _ = DiagnoseAsync(collect: false);

    private void OnDiagnostics(object sender, RoutedEventArgs e) => _ = DiagnoseAsync(collect: true);

    /// <summary>Remote diagnosis of the selected tablets (all, if none is selected).</summary>
    private async Task DiagnoseAsync(bool collect)
    {
        Tablets.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
        var rows = Tablets.SelectedItems.OfType<TabletRow>().Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0) rows = _tablets.Where(r => !string.IsNullOrWhiteSpace(r.Address)).ToList();
        if (rows.Count == 0) return;

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SipIntercom-Diagnose",
            DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));

        _run = new CancellationTokenSource();
        var ct = _run.Token;
        SetBusy(true);
        try
        {
            _adb ??= await GetAdbAsync(ct);
            if (_adb == null) return;
            await _adb.StartServerAsync(ct);
            var provisioner = new TabletProvisioner(_adb.RunAsync, Write);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                Write("");
                Write($"=== {row.Address} {row.Note} ===");
                row.Status = collect ? "Logs werden geholt …" : "Abfrage …";
                try
                {
                    if (collect)
                    {
                        var folder = Path.Combine(root, row.Address.Replace(':', '_'));
                        var files = await provisioner.CollectDiagnosticsAsync(row.ToEntry(), folder, ct);
                        Write($"{files.Count} Dateien in {folder}");
                        row.Status = "Logs geholt";
                    }
                    else
                    {
                        var status = await provisioner.QueryStatusAsync(row.ToEntry(), ct);
                        foreach (var line in status.Split('\n')) Write("  " + line.TrimEnd());
                        row.Status = StatusSummary(status);
                    }
                }
                catch (ProvisioningException ex)
                {
                    row.Status = "Nicht erreichbar";
                    Write("FEHLER: " + ex.Message);
                }
            }
            if (collect && Directory.Exists(root))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", root) { UseShellExecute = true });
            }
        }
        catch (OperationCanceledException)
        {
            Write("Abgebrochen.");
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
        Cancel.IsEnabled = busy;
        SettingsPanel.IsEnabled = !busy;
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

    public string Status
    {
        get => _status;
        set { _status = value; OnChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static TabletRow From(TabletEntry t) => new()
    {
        Address = t.Address, Note = t.Note, Username = t.Username, Password = t.Password, AuthUsername = t.AuthUsername,
    };

    public TabletEntry ToEntry() => new()
    {
        Address = Address.Trim(), Note = Note, Username = Username.Trim(), Password = Password,
        AuthUsername = string.IsNullOrWhiteSpace(AuthUsername) ? null : AuthUsername.Trim(),
    };
}
