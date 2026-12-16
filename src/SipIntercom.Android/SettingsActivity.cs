using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// Setup and settings: the values of appsettings.json that matter on a wall tablet. Everything else stays as it
/// is in the file (it lives in the app's storage and is kept when saving).
/// Fields fixed by the administrator are greyed out. Opened with <see cref="ExtraAdmin"/> (after the admin PIN),
/// every field gets a "Festlegen" box, and the settings can be hidden from users.
/// </summary>
[Activity(Name = "io.github.jniklas2.sipintercom.SettingsActivity", Label = "Einstellungen", Theme = "@style/SettingsTheme",
    Exported = false, WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class SettingsActivity : Activity
{
    private static readonly string[] Transports = ["UDP", "TCP"];
    private static readonly string[] DtmfModes = ["RFC 2833 / 4733 (RTP)", "SIP INFO"];

    public const string ExtraAdmin = "admin";

    private IntercomConfig _config = new();
    /// <summary>The user's own file without administrator settings, so that saving keeps their values.</summary>
    private IntercomConfig? _userConfig;
    private ConfigPolicy _policy = ConfigPolicy.Empty;
    private bool _admin;
    private readonly Dictionary<string, View> _fields = new();
    private readonly Dictionary<string, CheckBox> _locks = new();
    private CheckBox _lockSettings = null!;
    private EditText _newPin = null!;
    private EditText _server = null!, _port = null!, _user = null!, _password = null!, _authUser = null!, _localPort = null!;
    private EditText _stations = null!, _dtmfCode = null!, _updateSource = null!, _dndSchedule = null!;
    private Spinner _transport = null!, _dtmfMode = null!, _dndMode = null!;
    private CheckBox _startOnBoot = null!, _verbose = null!, _dndEnabled = null!;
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
        _updateSource = FindViewById<EditText>(Resource.Id.update_source)!;
        _transport = FindViewById<Spinner>(Resource.Id.transport)!;
        _dtmfMode = FindViewById<Spinner>(Resource.Id.dtmf_mode)!;
        _dndSchedule = FindViewById<EditText>(Resource.Id.dnd_schedule)!;
        _dndEnabled = FindViewById<CheckBox>(Resource.Id.dnd_enabled)!;
        _dndMode = FindViewById<Spinner>(Resource.Id.dnd_mode)!;
        _startOnBoot = FindViewById<CheckBox>(Resource.Id.start_on_boot)!;
        _verbose = FindViewById<CheckBox>(Resource.Id.verbose)!;
        _error = FindViewById<TextView>(Resource.Id.error)!;

        _transport.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerDropDownItem, Transports);
        _dtmfMode.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerDropDownItem, DtmfModes);
        _dndMode.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerDropDownItem,
            new[] { "Anrufe ohne Klingelton anzeigen", "Anrufe als besetzt abweisen" });

        _lockSettings = FindViewById<CheckBox>(Resource.Id.lock_settings)!;
        _newPin = FindViewById<EditText>(Resource.Id.new_pin)!;
        _admin = Intent?.GetBooleanExtra(ExtraAdmin, false) == true;

        _fields["Sip.Server"] = _server;
        _fields["Sip.Port"] = _port;
        _fields["Sip.Transport"] = _transport;
        _fields["Sip.Username"] = _user;
        _fields["Sip.Password"] = _password;
        _fields["Sip.AuthUsername"] = _authUser;
        _fields["Sip.LocalPort"] = _localPort;
        _fields["DoorStations"] = _stations;
        _fields["Door.DtmfCode"] = _dtmfCode;
        _fields["Door.DtmfMode"] = _dtmfMode;
        _fields["Update.Source"] = _updateSource;
        _fields["DoNotDisturb.Enabled"] = _dndEnabled;
        _fields["DoNotDisturb.Schedule"] = _dndSchedule;
        _fields["DoNotDisturb.Mode"] = _dndMode;
        _fields[ConfigPolicy.AutostartKey] = _startOnBoot;

        FindViewById(Resource.Id.save)!.Click += (_, _) => Save();
        FindViewById(Resource.Id.cancel)!.Click += (_, _) => Finish();

        Load();
    }

    private void Load()
    {
        var path = IntercomService.ConfigPath(this);
        _policy = AdminPolicy.Load(this);
        try
        {
            if (File.Exists(path))
            {
                var userJson = File.ReadAllText(path);
                _userConfig = IntercomConfig.Parse(userJson, validate: false);
                _config = _policy.Apply(userJson);
            }
            else
            {
                _config = _policy.Apply((string?)null);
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
        _updateSource.Text = _config.Update.Source ?? "";
        _dndEnabled.Checked = _config.DoNotDisturb.Enabled;
        _dndSchedule.Text = _config.DoNotDisturb.Schedule ?? "";
        _dndMode.SetSelection(_config.DoNotDisturb.Mode == DoNotDisturbMode.Reject ? 1 : 0);
        _startOnBoot.Checked = _policy.EnforcedAutostart ?? Prefs.StartOnBoot(this);
        _verbose.Checked = _config.Logging.Verbose;

        if (_admin)
        {
            Title = "Admin-Einstellungen";
            FindViewById(Resource.Id.admin_section)!.Visibility = ViewStates.Visible;
            _lockSettings.Checked = !_policy.SettingsAllowed;
            SetUpDeviceOwnerSection();
            foreach (var (path2, field) in _fields)
            {
                // A "Festlegen" box right after each field.
                var box = new CheckBox(this) { Text = "Festlegen", Checked = _policy.IsEnforced(path2) };
                var parent = (ViewGroup)field.Parent!;
                parent.AddView(box, parent.IndexOfChild(field) + 1);
                _locks[path2] = box;
            }
        }
        else
        {
            bool anyLocked = false;
            foreach (var (path2, field) in _fields)
            {
                if (_policy.IsEnforced(path2))
                {
                    field.Enabled = false;
                    field.Alpha = 0.5f;
                    anyLocked = true;
                }
            }
            if (anyLocked)
            {
                FindViewById(Resource.Id.policy_hint)!.Visibility = ViewStates.Visible;
            }
        }

        var version = PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName;
        SetUpUpdateCheck(version ?? "?");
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
        _config.Update.Source = string.IsNullOrWhiteSpace(_updateSource.Text) ? null : _updateSource.Text.Trim();
        _config.DoNotDisturb.Enabled = _dndEnabled.Checked;
        _config.DoNotDisturb.Schedule = string.IsNullOrWhiteSpace(_dndSchedule.Text) ? null : _dndSchedule.Text.Trim();
        _config.DoNotDisturb.Mode = _dndMode.SelectedItemPosition == 1 ? DoNotDisturbMode.Reject : DoNotDisturbMode.Silent;
        if (!QuietSchedule.TryParse(_config.DoNotDisturb.Schedule, out _, out var scheduleError))
        {
            ShowError(scheduleError!);
            return;
        }
        if (_config.Update.Source != null && !AppUpdater.IsValidSource(_config.Update.Source))
        {
            ShowError("Die Update-Quelle muss eine http(s)-Adresse sein (Netzwerkfreigaben gehen unter Android nicht).");
            return;
        }

        if (string.IsNullOrWhiteSpace(sip.Server) || string.IsNullOrWhiteSpace(sip.Username))
        {
            ShowError("SIP-Server und Benutzer sind nötig.");
            return;
        }

        var newPin = (_newPin.Text ?? "").Trim();
        if (_admin && newPin.Length > 0 && (newPin.Length < AdminPolicy.MinPinLength || !newPin.All(char.IsDigit)))
        {
            ShowError($"Die Admin-PIN muss aus mindestens {AdminPolicy.MinPinLength} Ziffern bestehen.");
            return;
        }

        try
        {
            _config.Validate();
            if (_admin)
            {
                // The administrator's values become the device's values; the checked ones are fixed.
                ConfigStore.Save(_config, IntercomService.ConfigPath(this));
                var locked = _locks.Where(l => l.Value.Checked && l.Key != ConfigPolicy.AutostartKey).Select(l => l.Key).ToList();
                bool? autostart = _locks[ConfigPolicy.AutostartKey].Checked ? _startOnBoot.Checked : null;
                AdminPolicy.Save(this, _config, locked, autostart, allowSettings: !_lockSettings.Checked);
                if (newPin.Length > 0)
                {
                    AdminPolicy.SetPin(this, newPin);
                }
            }
            else
            {
                // Values fixed by the administrator are not written into the user's file.
                ConfigStore.Save(_policy.WithoutEnforced(_config, _userConfig), IntercomService.ConfigPath(this));
            }
        }
        catch (Exception ex) when (ex is ConfigException or IOException)
        {
            ShowError(ex.Message);
            return;
        }

        if (_policy.EnforcedAutostart == null || _admin)
        {
            Prefs.SetStartOnBoot(this, _startOnBoot.Checked);
        }
        IntercomService.Restart(this);
        Finish();
    }

    /// <summary>"Nach Updates suchen", for users and the administrator: checks the update source at once.</summary>
    private void SetUpUpdateCheck(string version)
    {
        var versionText = FindViewById<TextView>(Resource.Id.version_text)!;
        void ShowUpdateInfo() => versionText.Text = string.IsNullOrWhiteSpace(_config.Update.Source)
            ? $"Version {version} · keine Update-Quelle eingestellt"
            : $"Version {version}\nUpdates: {AppUpdater.Info.Describe(DateTimeOffset.Now)}";
        ShowUpdateInfo();
        var check = FindViewById<Button>(Resource.Id.check_updates)!;
        check.Click += async (_, _) =>
        {
            var service = IntercomService.Instance;
            if (service == null)
            {
                Toast.MakeText(this, "Der Dienst läuft nicht, bitte die App neu starten.", ToastLength.Long)!.Show();
                return;
            }
            check.Enabled = false;
            try
            {
                var text = await service.CheckForUpdatesAsync();
                if (!string.IsNullOrEmpty(text)) Toast.MakeText(this, text, ToastLength.Long)!.Show();
            }
            finally
            {
                check.Enabled = true;
                ShowUpdateInfo();
            }
        };

    }

    private void SetUpDeviceOwnerSection()
    {
        bool owner = DeviceOwner.IsDeviceOwner(this);
        var kiosk = FindViewById<CheckBox>(Resource.Id.kiosk)!;
        kiosk.Checked = Prefs.Kiosk(this);
        kiosk.Enabled = owner;
        kiosk.CheckedChange += (_, e) =>
        {
            Prefs.SetKiosk(this, e.IsChecked);
            DeviceOwner.ApplyKiosk(this, e.IsChecked);
            MainActivity.KioskChanged();
        };

        FindViewById<TextView>(Resource.Id.owner_status)!.Text = owner
            ? "Geräteeigentümer: ja. Updates werden ohne Rückfrage installiert."
            : "Geräteeigentümer: nein. Updates fragen am Gerät nach. Einrichten per adb: " +
              "adb shell dpm set-device-owner io.github.jniklas2.sipintercom/.AdminReceiver";

        var remove = FindViewById<Button>(Resource.Id.remove_owner)!;
        remove.Visibility = owner ? ViewStates.Visible : ViewStates.Gone;
        remove.Click += (_, _) => new AlertDialog.Builder(this)
            .SetTitle("Geräteeigentümer entfernen?")!
            .SetMessage("Danach fragt Android bei jedem Update nach. Zurück geht es nur per adb (dpm set-device-owner).")!
            .SetPositiveButton("Entfernen", (_, _) =>
            {
                DeviceOwner.Remove(this);
                MainActivity.KioskChanged();
                SetUpDeviceOwnerStatusOnly();
            })!
            .SetNegativeButton("Abbrechen", (IDialogInterfaceOnClickListener?)null)!
            .Show();
    }

    private void SetUpDeviceOwnerStatusOnly()
    {
        FindViewById<TextView>(Resource.Id.owner_status)!.Text = "Geräteeigentümer: nein (entfernt).";
        FindViewById(Resource.Id.remove_owner)!.Visibility = ViewStates.Gone;
        FindViewById(Resource.Id.kiosk)!.Enabled = false;
    }

    private void ShowError(string text)
    {
        _error.Text = text;
        _error.Visibility = ViewStates.Visible;
    }
}
