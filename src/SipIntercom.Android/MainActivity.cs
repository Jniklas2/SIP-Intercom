using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// The only screen: status while idle, name with Annehmen/Ablehnen while it rings, video with Tür öffnen,
/// Stumm and Auflegen during a call. Can be set as home screen, so that a wall tablet shows nothing else.
/// </summary>
[Activity(
    Name = "io.github.jniklas2.sipintercom.MainActivity",
    Label = "@string/app_name",
    Theme = "@style/AppTheme",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
                           ConfigChanges.KeyboardHidden | ConfigChanges.Keyboard | ConfigChanges.Navigation)]
[IntentFilter([Intent.ActionMain], Categories = [Intent.CategoryHome, Intent.CategoryDefault])]
public sealed class MainActivity : Activity, ISurfaceHolderCallback
{
    private const int PermissionRequest = 1;

    private View _idlePanel = null!, _ringingPanel = null!, _callPanel = null!;
    private View _registrationDot = null!;
    private TextView _registrationText = null!, _lastEventText = null!, _errorText = null!;
    private TextView _ringingName = null!, _callName = null!, _callStatusText = null!, _noVideoText = null!;
    private Button _acceptButton = null!, _rejectButton = null!, _muteButton = null!, _doorButton = null!, _hangupButton = null!;
    private FrameLayout _videoContainer = null!;
    private SurfaceView _videoView = null!;
    private bool _setupOpened;
    private bool _accepting;

    /// <summary>True while this screen is in front; then it shows the call itself and no notification is needed.</summary>
    public static bool IsInFront { get; private set; }

    /// <summary>Intent that brings this screen to the front for a call.</summary>
    public static Intent CallIntent(Context context) =>
        new Intent(context, typeof(MainActivity))
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _current = this;

        // Show the call above the lock screen and switch the display on.
        SetShowWhenLocked(true);
        SetTurnScreenOn(true);

        SetContentView(Resource.Layout.activity_main);
        _idlePanel = FindViewById(Resource.Id.idle_panel)!;
        _ringingPanel = FindViewById(Resource.Id.ringing_panel)!;
        _callPanel = FindViewById(Resource.Id.call_panel)!;
        _registrationDot = FindViewById(Resource.Id.registration_dot)!;
        _registrationText = FindViewById<TextView>(Resource.Id.registration_text)!;
        _lastEventText = FindViewById<TextView>(Resource.Id.last_event_text)!;
        _errorText = FindViewById<TextView>(Resource.Id.error_text)!;
        _ringingName = FindViewById<TextView>(Resource.Id.ringing_name)!;
        _callName = FindViewById<TextView>(Resource.Id.call_name)!;
        _callStatusText = FindViewById<TextView>(Resource.Id.call_status_text)!;
        _noVideoText = FindViewById<TextView>(Resource.Id.no_video_text)!;
        _acceptButton = FindViewById<Button>(Resource.Id.accept_button)!;
        _rejectButton = FindViewById<Button>(Resource.Id.reject_button)!;
        _muteButton = FindViewById<Button>(Resource.Id.mute_button)!;
        _doorButton = FindViewById<Button>(Resource.Id.door_button)!;
        _hangupButton = FindViewById<Button>(Resource.Id.hangup_button)!;
        _videoContainer = FindViewById<FrameLayout>(Resource.Id.video_container)!;
        _videoView = FindViewById<SurfaceView>(Resource.Id.video_view)!;

        _videoView.Holder!.AddCallback(this);
        _videoContainer.LayoutChange += (_, _) => FitVideo();

        FindViewById(Resource.Id.settings_button)!.Click += (_, _) => OpenSettings();
        FindViewById(Resource.Id.dnd_button)!.Click += (_, _) => ChooseDoNotDisturb();
        FindViewById(Resource.Id.app_title)!.LongClick += (_, _) => OpenAdminSettings();
        _acceptButton.Click += async (_, _) =>
        {
            _accepting = true;
            Render();
            await (IntercomService.Instance?.AcceptAsync() ?? Task.FromResult(false));
            _accepting = false;
            Render();
        };
        _rejectButton.Click += (_, _) => IntercomService.Instance?.Reject();
        _hangupButton.Click += (_, _) => IntercomService.Instance?.Hangup();
        _muteButton.Click += (_, _) =>
        {
            var service = IntercomService.Instance;
            service?.SetMuted(!service.Muted);
        };
        _doorButton.Click += async (_, _) =>
        {
            _doorButton.Enabled = false;
            try
            {
                await (IntercomService.Instance?.OpenDoorAsync() ?? Task.CompletedTask);
            }
            finally
            {
                _doorButton.Enabled = true;
            }
        };

        IntercomService.Start(this);
        RequestPermissions();
    }

    protected override void OnResume()
    {
        base.OnResume();
        IsInFront = true;
        IntercomService.Changed += OnServiceChanged;
        IntercomService.Dnd.Changed += OnServiceChanged;
        _dndTick ??= new DndTick(this);
        _handler.PostDelayed(_dndTick, 10_000);
        IntercomService.Instance?.OnCallScreenShown();
        if (ApplyKiosk())
        {
            return; // pinned: system screens for permissions cannot be opened, and the device owner needs none of them
        }
        if (_permissionsRequested)
        {
            AskForNextPermission(); // back from a system screen: ask for the next permission, if any
        }
        Render();
    }

    protected override void OnDestroy()
    {
        if (_current == this) _current = null;
        base.OnDestroy();
    }

    protected override void OnPause()
    {
        IsInFront = false;
        IntercomService.Changed -= OnServiceChanged;
        IntercomService.Dnd.Changed -= OnServiceChanged;
        if (_dndTick != null) _handler.RemoveCallbacks(_dndTick);
        base.OnPause();
    }

    public override void OnBackPressed()
    {
        // As home screen there is nothing behind this one; during a call, Back must not hide the call.
        if (IntercomService.Instance?.CallState is null or CallState.Idle && !IsHomeScreen())
        {
            MoveTaskToBack(true);
        }
    }

    private bool IsHomeScreen()
    {
        var home = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryHome);
        var info = PackageManager!.ResolveActivity(home, PackageInfoFlags.MatchDefaultOnly);
        return info?.ActivityInfo?.PackageName == PackageName;
    }

    private void OnServiceChanged() => RunOnUiThread(Render);

    private static readonly TimeSpan LastEventVisible = TimeSpan.FromMinutes(1);

    private static readonly string[] Weekdays = ["Sonntag", "Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag"];

    /// <summary>"Mittwoch 16.12.2026", German whatever language the tablet is set to.</summary>
    internal static string GermanDate(DateTime date) => $"{Weekdays[(int)date.DayOfWeek]} {date:dd.MM.yyyy}";

    private readonly Handler _handler = new(Looper.MainLooper!);
    private DndTick? _dndTick;

    /// <summary>Redraws every ten seconds: date, the "Nicht stören" schedule and the last event change by themselves.</summary>
    private sealed class DndTick(MainActivity activity) : Java.Lang.Object, Java.Lang.IRunnable
    {
        public void Run()
        {
            activity.Render();
            activity._handler.PostDelayed(this, 10_000);
        }
    }

    /// <summary>"Nicht stören" by hand: for a while, until switched off, or off.</summary>
    private void ChooseDoNotDisturb()
    {
        var dnd = IntercomService.Dnd;
        var options = new List<(string Text, Action Apply)>
        {
            ("30 Minuten", () => dnd.EnableFor(TimeSpan.FromMinutes(30))),
            ("1 Stunde", () => dnd.EnableFor(TimeSpan.FromHours(1))),
            ("2 Stunden", () => dnd.EnableFor(TimeSpan.FromHours(2))),
            ("4 Stunden", () => dnd.EnableFor(TimeSpan.FromHours(4))),
            ("Bis zum Ausschalten", dnd.EnableUntilOff),
        };
        if (dnd.IsActive) options.Add(("Ausschalten", dnd.Disable));

        new AlertDialog.Builder(this, Resource.Style.DarkDialog)
            .SetTitle(dnd.Describe() is { } state ? "🔕  " + state : "🔔  Klingeln ist an")!
            .SetItems(options.Select(o => o.Text).ToArray(), (_, e) => options[e.Which].Apply())!
            .SetNegativeButton("Abbrechen", (_, _) => { })!
            .Show();
    }

    /// <summary>Pins the app (kiosk mode as device owner) or releases it. True if pinned.</summary>
    private bool ApplyKiosk()
    {
        var activityManager = (ActivityManager)GetSystemService(ActivityService)!;
        bool pinned = activityManager.LockTaskModeState != LockTaskMode.None;
        bool wanted = DeviceOwner.KioskActive(this);
        try
        {
            if (wanted && !pinned) StartLockTask();
            else if (!wanted && pinned) StopLockTask();
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, "Kiosk-Modus: " + ex.Message, ToastLength.Long)!.Show();
        }
        HideSystemBars(wanted);
        return wanted;
    }

    /// <summary>
    /// In kiosk mode the navigation and status bar are hidden (immersive). A swipe from the edge shows them for a
    /// moment; their buttons do nothing while the app is pinned.
    /// </summary>
    private void HideSystemBars(bool hide)
    {
#pragma warning disable CA1422, CS0618 // the WindowInsetsController replacement needs Android 11
        const SystemUiFlags Hidden = SystemUiFlags.HideNavigation | SystemUiFlags.Fullscreen | SystemUiFlags.ImmersiveSticky
            | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutStable;
        var decor = Window?.DecorView;
        if (decor != null) decor.SystemUiVisibility = (StatusBarVisibility)(hide ? Hidden : SystemUiFlags.Visible);
#pragma warning restore CA1422, CS0618
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) HideSystemBars(DeviceOwner.KioskActive(this)); // dialogs and the keyboard bring them back
    }

    /// <summary>
    /// Called after the kiosk switch changed (admin settings or admin tool): releases the pinning at once; switching
    /// it on takes effect at once if this screen is in front, otherwise when it is in front again (OnResume).
    /// </summary>
    public static void KioskChanged()
    {
        if (_current != null && (IsInFront || !DeviceOwner.KioskActive(_current))) _current.ApplyKiosk();
    }

    private static MainActivity? _current;

    private void Render()
    {
        var service = IntercomService.Instance;
        var state = service?.CallState ?? CallState.Idle;

        // A ringing or active call keeps the display on.
        if (state == CallState.Idle)
        {
            Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
        }
        else
        {
            Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        }

        switch (state)
        {
            case CallState.Ringing or CallState.Connecting:
                _ringingName.Text = service!.Caller?.DisplayName ?? "";
                bool canAnswer = state == CallState.Ringing && !_accepting;
                _acceptButton.Enabled = canAnswer;
                _rejectButton.Enabled = canAnswer;
                _acceptButton.Text = state == CallState.Connecting || _accepting ? "Verbinde …" : "Annehmen";
                Show(_ringingPanel);
                break;

            case CallState.InCall:
                _callName.Text = service!.Caller?.DisplayName ?? "";
                _callStatusText.Text = service.DoorStatus ?? "";
                _muteButton.Text = service.Muted ? "Stumm aus" : "Stumm";
                _muteButton.BackgroundTintList = global::Android.Content.Res.ColorStateList.ValueOf(
                    service.Muted ? Color.ParseColor("#F9A825") : Color.ParseColor("#455A64"));
                RenderVideoStatus(service);
                FitVideo();
                Show(_callPanel);
                break;

            default:
                RenderIdle(service);
                Show(_idlePanel);
                break;
        }
    }

    private void RenderIdle(IntercomService? service)
    {
        var registration = service?.Registration ?? RegistrationState.NotRegistered;
        var color = registration switch
        {
            RegistrationState.Registered => Color.ParseColor("#43A047"),
            RegistrationState.Registering => Color.ParseColor("#FDD835"),
            RegistrationState.Failed => Color.ParseColor("#E53935"),
            _ => Color.ParseColor("#9E9E9E"),
        };
        var dot = new GradientDrawable();
        dot.SetShape(ShapeType.Oval);
        dot.SetColor(color);
        _registrationDot.Background = dot;
        _registrationText.Text = service?.RegistrationText ?? "Startet …";
        // "Aufgelegt" and the like only for a minute, then the start screen is clean again.
        bool recent = service != null && DateTime.UtcNow - service.LastEventTime < LastEventVisible;
        _lastEventText.Text = recent ? service!.LastEvent ?? "" : "";
        _lastEventText.Visibility = string.IsNullOrEmpty(_lastEventText.Text) ? ViewStates.Gone : ViewStates.Visible;
        FindViewById<TextView>(Resource.Id.date_text)!.Text = GermanDate(DateTime.Now);

        var dnd = IntercomService.Dnd.Describe();
        var dndText = FindViewById<TextView>(Resource.Id.dnd_text)!;
        dndText.Text = dnd == null ? "" : IntercomService.Dnd.Mode == DoNotDisturbMode.Reject ? "Anrufe werden abgewiesen" : "Anrufe kommen ohne Klingelton";
        dndText.Visibility = dnd == null ? ViewStates.Gone : ViewStates.Visible;
        var dndButton = FindViewById<Button>(Resource.Id.dnd_button)!;
        dndButton.Visibility = IntercomService.Dnd.Allowed ? ViewStates.Visible : ViewStates.Gone;
        dndButton.Text = dnd == null ? "🔕  Nicht stören" : "🔕  " + dnd;
        dndButton.SetBackgroundResource(dnd == null ? Resource.Drawable.pill_button : Resource.Drawable.pill_button_active);

        // The administrator can hide the settings; the setup of an unconfigured device stays reachable.
        bool settingsAllowed = service == null || service.Policy.SettingsAllowed || service.NeedsSetup;
        FindViewById(Resource.Id.settings_button)!.Visibility = settingsAllowed ? ViewStates.Visible : ViewStates.Gone;

        var error = service?.StartError;
        _errorText.Text = error ?? "";
        _errorText.Visibility = string.IsNullOrEmpty(error) ? ViewStates.Gone : ViewStates.Visible;

        // First start: go to the setup by itself, once.
        if (service is { NeedsSetup: true } && !_setupOpened)
        {
            _setupOpened = true;
            OpenSettings();
        }
    }

    private void RenderVideoStatus(IntercomService service)
    {
        string? text = !service.VideoAvailable
            ? "Video nicht verfügbar (kein H.264/VP8-Decoder auf diesem Gerät)"
            : service.Video switch
            {
                VideoStatus.Playing => null,
                VideoStatus.NotNegotiated => "Kein Video: Die Sprechstelle bzw. FreePBX sendet kein Video (Details im Log).",
                VideoStatus.NoData => "Kein Video empfangen. Netzwerk und FreePBX-Videoeinstellungen prüfen (Details im Log).",
                VideoStatus.NotDecodable => "Video kommt an, kann aber nicht angezeigt werden (Details im Log).",
                _ => "Warte auf Video …",
            };
        _noVideoText.Text = text ?? "";
        _noVideoText.Visibility = text == null ? ViewStates.Gone : ViewStates.Visible;
    }

    /// <summary>Scales the video surface to the container, keeping the picture's aspect ratio.</summary>
    private void FitVideo()
    {
        var service = IntercomService.Instance;
        int videoWidth = service?.VideoWidth ?? 0, videoHeight = service?.VideoHeight ?? 0;
        int width = _videoContainer.Width, height = _videoContainer.Height;
        if (videoWidth <= 0 || videoHeight <= 0 || width <= 0 || height <= 0) return;

        double scale = Math.Min((double)width / videoWidth, (double)height / videoHeight);
        int w = (int)(videoWidth * scale), h = (int)(videoHeight * scale);
        var current = _videoView.LayoutParameters!;
        if (current.Width == w && current.Height == h) return;
        _videoView.LayoutParameters = new FrameLayout.LayoutParams(w, h, GravityFlags.Center);
    }

    private void Show(View panel)
    {
        _idlePanel.Visibility = panel == _idlePanel ? ViewStates.Visible : ViewStates.Gone;
        _ringingPanel.Visibility = panel == _ringingPanel ? ViewStates.Visible : ViewStates.Gone;
        _callPanel.Visibility = panel == _callPanel ? ViewStates.Visible : ViewStates.Gone;
    }

    private void OpenSettings()
    {
        if (IntercomService.Instance?.CallState is not (null or CallState.Idle))
        {
            Toast.MakeText(this, "Während eines Anrufs können die Einstellungen nicht geändert werden.", ToastLength.Long)!.Show();
            return;
        }
        StartActivity(new Intent(this, typeof(SettingsActivity)));
    }

    /// <summary>Long press on the title: the administrator settings, after the admin PIN (set on first use).</summary>
    private void OpenAdminSettings()
    {
        if (IntercomService.Instance?.CallState is not (null or CallState.Idle)) return;

        bool hasPin = AdminPolicy.HasPin(this);
        var input = new EditText(this)
        {
            InputType = global::Android.Text.InputTypes.ClassNumber | global::Android.Text.InputTypes.NumberVariationPassword,
        };
        var padding = (int)(24 * Resources!.DisplayMetrics!.Density);
        var frame = new FrameLayout(this);
        frame.SetPadding(padding, padding / 2, padding, 0);
        frame.AddView(input);

        new AlertDialog.Builder(this)
            .SetTitle(hasPin ? "Admin-PIN" : "Admin-PIN festlegen")!
            .SetMessage(hasPin ? "PIN eingeben, um die Admin-Einstellungen zu öffnen."
                               : $"Noch keine Admin-PIN vergeben. Bitte eine PIN mit mindestens {AdminPolicy.MinPinLength} Ziffern festlegen.")!
            .SetView(frame)!
            .SetPositiveButton("OK", (_, _) =>
            {
                var pin = (input.Text ?? "").Trim();
                if (!hasPin)
                {
                    if (pin.Length < AdminPolicy.MinPinLength || !pin.All(char.IsDigit))
                    {
                        Toast.MakeText(this, $"Mindestens {AdminPolicy.MinPinLength} Ziffern.", ToastLength.Long)!.Show();
                        return;
                    }
                    AdminPolicy.SetPin(this, pin);
                }
                else
                {
                    switch (AdminPolicy.CheckPin(this, pin))
                    {
                        case AdminPolicy.PinResult.Wrong:
                            Toast.MakeText(this, "Falsche PIN.", ToastLength.Short)!.Show();
                            return;
                        case AdminPolicy.PinResult.LockedOut:
                            Toast.MakeText(this, "Zu viele Fehlversuche, bitte eine Minute warten.", ToastLength.Long)!.Show();
                            return;
                    }
                }
                StartActivity(new Intent(this, typeof(SettingsActivity)).PutExtra(SettingsActivity.ExtraAdmin, true));
            })!
            .SetNegativeButton("Abbrechen", (IDialogInterfaceOnClickListener?)null)!
            .Show();
    }

    private void RequestPermissions()
    {
        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            RequestPermissions([Manifest.Permission.RecordAudio], PermissionRequest);
        }
        else
        {
            _permissionsRequested = true; // OnResume asks for the rest
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PermissionRequest)
        {
            if (grantResults.Length > 0 && grantResults[0] != Permission.Granted)
            {
                Toast.MakeText(this, "Ohne Mikrofon hört die Sprechstelle nichts.", ToastLength.Long)!.Show();
            }
            _permissionsRequested = true; // OnResume follows and asks for the rest
        }
    }

    /// <summary>
    /// Asks for the next missing special permission, one at a time (each opens a system screen; the next one is
    /// asked when the user comes back from it).
    /// </summary>
    private void AskForNextPermission()
    {
        if (!AskForBatteryExemption())
        {
            AskForOverlay();
        }
    }

    private bool _permissionsRequested;

    /// <summary>"Über anderen Apps einblenden": needed to open the app after booting and when it rings.</summary>
    private void AskForOverlay()
    {
        if (Prefs.CanComeToFront(this) || Prefs.AskedOverlay(this)) return;
        Prefs.SetAskedOverlay(this);
        Toast.MakeText(this, "Bitte „Über anderen Apps einblenden“ erlauben, damit die Sprechstelle beim Klingeln nach vorne kommt.",
            ToastLength.Long)!.Show();
        try
        {
            StartActivity(new Intent(global::Android.Provider.Settings.ActionManageOverlayPermission,
                global::Android.Net.Uri.Parse("package:" + PackageName)));
        }
        catch (ActivityNotFoundException)
        {
            // Some devices do not offer this screen.
        }
    }

    /// <summary>Without this, Android may stop the registration in deep sleep and calls get lost. True if asked now.</summary>
    private bool AskForBatteryExemption()
    {
        var power = (PowerManager)GetSystemService(PowerService)!;
        if (power.IsIgnoringBatteryOptimizations(PackageName) || Prefs.AskedBattery(this)) return false;
        Prefs.SetAskedBattery(this);
        try
        {
            var intent = new Intent(global::Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations,
                global::Android.Net.Uri.Parse("package:" + PackageName));
            StartActivity(intent);
            return true;
        }
        catch (ActivityNotFoundException)
        {
            // Some devices do not offer this dialog.
            return false;
        }
    }

    public void SurfaceCreated(ISurfaceHolder holder) => VideoSurface.Set(holder.Surface);

    public void SurfaceChanged(ISurfaceHolder holder, [GeneratedEnum] Format format, int width, int height)
    {
        if (VideoSurface.Current != holder.Surface) VideoSurface.Set(holder.Surface);
    }

    public void SurfaceDestroyed(ISurfaceHolder holder) => VideoSurface.Set(null);
}
