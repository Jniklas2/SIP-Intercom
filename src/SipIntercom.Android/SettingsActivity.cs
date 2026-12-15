using Android.App;
using Android.OS;
using Android.Views;
using Android.Widget;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// Setup and settings: the values of appsettings.json that matter on a wall tablet. Everything else stays as it
/// is in the file (it lives in the app's storage and is kept when saving).
/// </summary>
[Activity(Name = "io.github.jniklas2.sipintercom.SettingsActivity", Label = "Einstellungen", Theme = "@style/SettingsTheme",
    Exported = false, WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class SettingsActivity : Activity
{
    private static readonly string[] Transports = ["UDP", "TCP"];
    private static readonly string[] DtmfModes = ["RFC 2833 / 4733 (RTP)", "SIP INFO"];

    private IntercomConfig _config = new();
    private EditText _server = null!, _port = null!, _user = null!, _password = null!, _authUser = null!, _localPort = null!;
    private EditText _stations = null!, _dtmfCode = null!;
    private Spinner _transport = null!, _dtmfMode = null!;
    private CheckBox _startOnBoot = null!, _verbose = null!;
    private TextView _error = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_settings);

        _server = FindViewById<EditText>(Resource.Id.server)!;
        _port = FindViewById<EditText>(Resource.Id.port)!;
        _user = FindViewById<EditText>(Resource.Id.user)!;
        _password = FindViewById<EditText>(Resource.Id.password)!;
        _authUser = FindViewById<EditText>(Resource.Id.auth_user)!;
        _localPort = FindViewById<EditText>(Resource.Id.local_port)!;
        _stations = FindViewById<EditText>(Resource.Id.stations)!;
        _dtmfCode = FindViewById<EditText>(Resource.Id.dtmf_code)!;
        _transport = FindViewById<Spinner>(Resource.Id.transport)!;
        _dtmfMode = FindViewById<Spinner>(Resource.Id.dtmf_mode)!;
        _startOnBoot = FindViewById<CheckBox>(Resource.Id.start_on_boot)!;
        _verbose = FindViewById<CheckBox>(Resource.Id.verbose)!;
        _error = FindViewById<TextView>(Resource.Id.error)!;

        _transport.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerDropDownItem, Transports);
        _dtmfMode.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerDropDownItem, DtmfModes);

        FindViewById(Resource.Id.save)!.Click += (_, _) => Save();
        FindViewById(Resource.Id.cancel)!.Click += (_, _) => Finish();

        Load();
    }

    private void Load()
    {
        var path = IntercomService.ConfigPath(this);
        try
        {
            if (File.Exists(path))
            {
                _config = IntercomConfig.Load(path, validate: false);
            }
        }
        catch (Exception ex) when (ex is ConfigException or System.Text.Json.JsonException or IOException)
        {
            ShowError($"Die gespeicherten Einstellungen sind fehlerhaft und werden beim Speichern ersetzt: {ex.Message}");
        }

        var sip = _config.Sip;
        _server.Text = sip.Server;
        _port.Text = sip.Port.ToString();
        _user.Text = sip.Username;
        _password.Text = sip.Password;
        _authUser.Text = sip.AuthUsername ?? "";
        _localPort.Text = sip.LocalPort.ToString();
        _transport.SetSelection(sip.Transport == SipTransportKind.Tcp ? 1 : 0);
        _stations.Text = string.Join("\n", _config.DoorStations.Select(s => $"{s.SipUser} = {s.Name}"));
        _dtmfCode.Text = _config.Door.DtmfCode;
        _dtmfMode.SetSelection(_config.Door.DtmfMode == DtmfMode.Info ? 1 : 0);
        _startOnBoot.Checked = Prefs.StartOnBoot(this);
        _verbose.Checked = _config.Logging.Verbose;

        var version = PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName;
        FindViewById<TextView>(Resource.Id.info)!.Text =
            $"Version {version} · Einstellungen: {IntercomService.ConfigPath(this)} · Log: adb logcat -s SipIntercom";
    }

    private void Save()
    {
        _error.Visibility = ViewStates.Gone;
        if (!int.TryParse(_port.Text, out int port) || !int.TryParse(_localPort.Text, out int localPort))
        {
            ShowError("Port und lokaler Port müssen Zahlen sein.");
            return;
        }

        var stations = new List<DoorStationSettings>();
        foreach (var line in (_stations.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = line.IndexOf('=');
            if (separator <= 0)
            {
                ShowError($"Sprechstelle „{line}“: bitte als „SIP-Benutzer = Name“ eintragen.");
                return;
            }
            stations.Add(new DoorStationSettings { SipUser = line[..separator].Trim(), Name = line[(separator + 1)..].Trim() });
        }

        var sip = _config.Sip;
        sip.Server = (_server.Text ?? "").Trim();
        sip.Port = port;
        sip.Username = (_user.Text ?? "").Trim();
        sip.Password = _password.Text ?? "";
        sip.AuthUsername = string.IsNullOrWhiteSpace(_authUser.Text) ? null : _authUser.Text.Trim();
        sip.LocalPort = localPort;
        sip.Transport = _transport.SelectedItemPosition == 1 ? SipTransportKind.Tcp : SipTransportKind.Udp;
        _config.DoorStations = stations;
        _config.Door.DtmfCode = (_dtmfCode.Text ?? "").Trim();
        _config.Door.DtmfMode = _dtmfMode.SelectedItemPosition == 1 ? DtmfMode.Info : DtmfMode.Rfc2833;
        _config.Logging.Verbose = _verbose.Checked;

        if (string.IsNullOrWhiteSpace(sip.Server) || string.IsNullOrWhiteSpace(sip.Username))
        {
            ShowError("SIP-Server und Benutzer sind nötig.");
            return;
        }

        try
        {
            _config.Validate();
            ConfigStore.Save(_config, IntercomService.ConfigPath(this));
        }
        catch (Exception ex) when (ex is ConfigException or IOException)
        {
            ShowError(ex.Message);
            return;
        }

        Prefs.SetStartOnBoot(this, _startOnBoot.Checked);
        IntercomService.Restart(this);
        Finish();
    }

    private void ShowError(string text)
    {
        _error.Text = text;
        _error.Visibility = ViewStates.Visible;
    }
}
