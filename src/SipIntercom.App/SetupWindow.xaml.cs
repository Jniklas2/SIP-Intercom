using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using SipIntercom.Core;

namespace SipIntercom.App;

/// <summary>
/// Small setup dialog for the settings most people need: SIP account, door station names and door code.
/// Everything else stays as it is in the file and can still be edited there.
/// </summary>
public partial class SetupWindow : Window
{
    private const string LockedHint = "Vom Administrator festgelegt";

    private readonly IntercomConfig _config;
    private readonly ConfigPolicy _policy;
    private readonly ObservableCollection<DoorStationSettings> _stations;

    /// <summary>The saved configuration after <see cref="Window.ShowDialog"/> returned true.</summary>
    public IntercomConfig Result => _config;

    /// <summary>State of "Mit Windows starten" after <see cref="Window.ShowDialog"/> returned true.</summary>
    public bool AutostartEnabled => AutostartBox.IsChecked == true;

    /// <param name="config">Copy of the configuration to edit (administrator settings already applied); it is changed in place.</param>
    /// <param name="policy">Administrator settings: enforced fields are shown but cannot be changed.</param>
    private Func<Task<string>>? _checkForUpdates;

    /// <summary>Shows "Nach Updates suchen"; the task returns the sentence to show.</summary>
    public Func<Task<string>>? CheckForUpdates
    {
        get => _checkForUpdates;
        set
        {
            _checkForUpdates = value;
            UpdateButton.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
            ShowUpdateInfo();
        }
    }

    private Func<string>? _updateInfo;

    /// <summary>Last and next update check, shown next to the button.</summary>
    public Func<string>? UpdateInfo
    {
        get => _updateInfo;
        set
        {
            _updateInfo = value;
            ShowUpdateInfo();
        }
    }

    private void ShowUpdateInfo()
    {
        var text = _checkForUpdates != null ? _updateInfo?.Invoke() : null;
        UpdateText.Text = text == null ? "" : "Updates: " + text;
        UpdateText.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_checkForUpdates == null) return;
        UpdateButton.IsEnabled = false;
        try
        {
            var text = await _checkForUpdates();
            MessageBox.Show(this, string.IsNullOrEmpty(text) ? "Keine Antwort von der Update-Prüfung." : text, Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            UpdateButton.IsEnabled = true;
            ShowUpdateInfo();
        }
    }

    public SetupWindow(IntercomConfig config, string configPath, bool firstRun, ConfigPolicy policy)
    {
        InitializeComponent();
        _config = config;
        _policy = policy;

        if (!firstRun)
        {
            Title = "SIP-Intercom – Einstellungen";
            IntroText.Text = "Nach dem Speichern meldet sich das Programm mit den neuen Einstellungen neu an.";
        }

        ServerBox.Text = config.Sip.Server;
        PortBox.Text = config.Sip.Port.ToString();
        TransportBox.SelectedIndex = config.Sip.Transport == SipTransportKind.Tcp ? 1 : 0;
        UserBox.Text = config.Sip.Username;
        PasswordBox.Password = config.Sip.Password;
        AuthUserBox.Text = config.Sip.AuthUsername ?? "";
        LocalPortBox.Text = config.Sip.LocalPort.ToString();

        _stations = new ObservableCollection<DoorStationSettings>(
            config.DoorStations.Select(s => new DoorStationSettings { SipUser = s.SipUser, Name = s.Name }));
        StationsGrid.ItemsSource = _stations;

        DtmfCodeBox.Text = config.Door.DtmfCode;
        DtmfModeBox.SelectedIndex = config.Door.DtmfMode == DtmfMode.Info ? 1 : 0;
        StartMinimizedBox.IsChecked = config.Ui.StartMinimized;
        UpdateSourceBox.Text = config.Update.Source ?? "";
        DndEnabledBox.IsChecked = config.DoNotDisturb.Enabled;
        DndScheduleBox.Text = config.DoNotDisturb.Schedule ?? "";
        DndModeBox.SelectedIndex = config.DoNotDisturb.Mode == DoNotDisturbMode.Reject ? 1 : 0;
        AutostartBox.IsChecked = policy.EnforcedAutostart ?? (firstRun ? policy.DefaultAutostart ?? true : Autostart.IsEnabled());

        Lock(ServerBox, "Sip.Server");
        Lock(PortBox, "Sip.Port");
        Lock(TransportBox, "Sip.Transport");
        Lock(UserBox, "Sip.Username");
        Lock(PasswordBox, "Sip.Password");
        Lock(AuthUserBox, "Sip.AuthUsername");
        Lock(LocalPortBox, "Sip.LocalPort");
        Lock(StationsGrid, "DoorStations");
        Lock(DtmfCodeBox, "Door.DtmfCode");
        Lock(DtmfModeBox, "Door.DtmfMode");
        Lock(AutostartBox, ConfigPolicy.AutostartKey);
        Lock(StartMinimizedBox, "Ui.StartMinimized");
        Lock(UpdateSourceBox, "Update.Source");
        Lock(DndEnabledBox, "DoNotDisturb.Enabled");
        Lock(DndScheduleBox, "DoNotDisturb.Schedule");
        Lock(DndModeBox, "DoNotDisturb.Mode");

        Loaded += (_, _) => new Control[] { ServerBox, UserBox, PasswordBox }
            .FirstOrDefault(c => c.IsEnabled && c is not TextBox { Text.Length: > 0 } && c is not PasswordBox { Password.Length: > 0 })
            ?.Focus();
    }

    /// <summary>Greys out a field the administrator has fixed.</summary>
    private void Lock(Control control, string path)
    {
        if (!_policy.IsEnforced(path)) return;
        control.IsEnabled = false;
        control.ToolTip = LockedHint;
        ToolTipService.SetShowOnDisabled(control, true);
        PolicyText.Visibility = Visibility.Visible;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        StationsGrid.CommitEdit(DataGridEditingUnit.Row, true);

        var errors = new List<string>();
        int port = ParsePort(PortBox.Text, "Port", 1, errors);
        int localPort = ParsePort(LocalPortBox.Text, "Lokaler Port", 0, errors);

        _config.Sip.Server = ServerBox.Text.Trim();
        _config.Sip.Port = port;
        _config.Sip.Transport = TransportBox.SelectedIndex == 1 ? SipTransportKind.Tcp : SipTransportKind.Udp;
        _config.Sip.Username = UserBox.Text.Trim();
        _config.Sip.Password = PasswordBox.Password;
        _config.Sip.AuthUsername = string.IsNullOrWhiteSpace(AuthUserBox.Text) ? "" : AuthUserBox.Text.Trim();
        _config.Sip.LocalPort = localPort;
        _config.DoorStations = _stations
            .Where(s => !string.IsNullOrWhiteSpace(s.SipUser) || !string.IsNullOrWhiteSpace(s.Name))
            .Select(s => new DoorStationSettings { SipUser = s.SipUser?.Trim() ?? "", Name = s.Name?.Trim() ?? "" })
            .ToList();
        _config.Door.DtmfCode = DtmfCodeBox.Text.Trim();
        _config.Door.DtmfMode = DtmfModeBox.SelectedIndex == 1 ? DtmfMode.Info : DtmfMode.Rfc2833;
        _config.Ui.StartMinimized = StartMinimizedBox.IsChecked == true;
        _config.Update.Source = string.IsNullOrWhiteSpace(UpdateSourceBox.Text) ? null : UpdateSourceBox.Text.Trim();
        _config.DoNotDisturb.Enabled = DndEnabledBox.IsChecked == true;
        _config.DoNotDisturb.Schedule = string.IsNullOrWhiteSpace(DndScheduleBox.Text) ? null : DndScheduleBox.Text.Trim();
        _config.DoNotDisturb.Mode = DndModeBox.SelectedIndex == 1 ? DoNotDisturbMode.Reject : DoNotDisturbMode.Silent;

        if (string.IsNullOrEmpty(_config.Sip.Password) && !_policy.IsEnforced("Sip.Password"))
        {
            errors.Add("Passwort fehlt.");
        }

        if (errors.Count == 0)
        {
            try
            {
                _config.Validate();
            }
            catch (ConfigException ex)
            {
                errors.AddRange(ex.Message.Split(Environment.NewLine).Skip(1));
            }
        }

        if (errors.Count > 0)
        {
            ErrorText.Text = string.Join(Environment.NewLine, errors.Select(ToGerman));
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        DialogResult = true;
    }

    private static int ParsePort(string text, string name, int min, List<string> errors)
    {
        if (int.TryParse(text.Trim(), out int value) && value >= min && value <= 65535)
        {
            return value;
        }
        errors.Add($"{name} muss eine Zahl zwischen {min} und 65535 sein.");
        return 0;
    }

    /// <summary>Uses the field names of this dialog instead of the JSON names.</summary>
    private static string ToGerman(string error) => error
        .Replace("Sip.Server fehlt.", "SIP-Server fehlt.")
        .Replace("Sip.Username fehlt.", "Benutzer fehlt.")
        .Replace("Door.DtmfCode", "Türcode")
        .Replace("Update.Source", "Update-Quelle")
        .Replace("Jeder Eintrag in DoorStations braucht SipUser und Name.", "Jede Sprechstelle braucht SIP-Benutzer und Name.");
}
