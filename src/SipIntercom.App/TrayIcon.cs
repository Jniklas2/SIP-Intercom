using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using SipIntercom.Core;
using Drawing = System.Drawing;

namespace SipIntercom.App;

/// <summary>
/// Icon in the notification area (system tray). Shows the registration state as a coloured dot and
/// offers open, settings and exit.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int IconSize = 32;

    private readonly TaskbarIcon _taskbarIcon;
    private readonly Drawing.Icon _baseIcon;
    private Drawing.Icon? _statusIcon;
    private RegistrationState _state = RegistrationState.NotRegistered;

    public event Action? OpenRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;
    public event Action? UpdateCheckRequested;

    private readonly MenuItem _dndMenu;
    private readonly DoNotDisturb _dnd;
    private string _registrationText = "SIP-Intercom";
    private string? _dndText;

    /// <param name="settingsAllowed">False if the administrator hid the settings dialog.</param>
    public TrayIcon(string configPath, string logDirectory, DoNotDisturb dnd, bool settingsAllowed = true)
    {
        _dnd = dnd;
        using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream)
        {
            _baseIcon = new Drawing.Icon(stream, IconSize, IconSize);
        }

        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("DarkContextMenu") };
        menu.Items.Add(MenuItem("Öffnen", () => OpenRequested?.Invoke(), bold: true));
        if (settingsAllowed)
        {
            menu.Items.Add(MenuItem("Einstellungen …", () => SettingsRequested?.Invoke()));
        }
        _dndMenu = new MenuItem { Header = "Nicht stören" };
        _dndMenu.Items.Add(new Separator()); // placeholder, so it opens as a submenu
        _dndMenu.SubmenuOpened += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, _dndMenu)) DoNotDisturbMenu.Fill(_dndMenu.Items, _dnd);
        };
        menu.Items.Add(_dndMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("Konfigurationsordner öffnen", () => OpenFolder(Path.GetDirectoryName(Path.GetFullPath(configPath))!)));
        menu.Items.Add(MenuItem("Logordner öffnen", () => OpenFolder(logDirectory)));
        menu.Items.Add(MenuItem("Nach Updates suchen", () => UpdateCheckRequested?.Invoke()));
        menu.Items.Add(new MenuItem { Header = $"Version {Installation.CurrentVersion}", IsEnabled = false });
        if (settingsAllowed)
        {
            // Only for users who may see the settings: last and next update check, fresh on every opening.
            var updateInfo = new MenuItem { IsEnabled = false };
            menu.Items.Add(updateInfo);
            menu.Opened += (_, _) => updateInfo.Header = "Updates: " + UpdateService.Info.Describe(DateTimeOffset.Now);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("Beenden", () => ExitRequested?.Invoke()));

        _taskbarIcon = new TaskbarIcon
        {
            ToolTipText = "SIP-Intercom",
            Icon = _baseIcon,
            ContextMenu = menu,
            MenuActivation = PopupActivationMode.RightClick,
            NoLeftClickDelay = true,
        };
        _taskbarIcon.TrayLeftMouseUp += (_, _) => OpenRequested?.Invoke();
        _taskbarIcon.TrayBalloonTipClicked += (_, _) => OpenRequested?.Invoke();
        // No efficiency mode: the program must react to calls immediately while it sits in the tray.
        _taskbarIcon.ForceCreate(enablesEfficiencyMode: false);

        SetRegistration(RegistrationState.Registering, "Starte …");
    }

    private static MenuItem MenuItem(string header, Action action, bool bold = false)
    {
        var item = new MenuItem { Header = header };
        if (bold)
        {
            item.FontWeight = FontWeights.SemiBold;
        }
        item.Click += (_, _) => action();
        return item;
    }

    public void SetRegistration(RegistrationState state, string? detail)
    {
        var text = state switch
        {
            RegistrationState.Registered => "angemeldet",
            RegistrationState.Registering => "Anmeldung …",
            RegistrationState.Failed => "Anmeldung fehlgeschlagen",
            _ => "nicht angemeldet",
        };
        if (!string.IsNullOrWhiteSpace(detail) && state != RegistrationState.Registering)
        {
            text += " – " + detail;
        }
        _registrationText = "SIP-Intercom: " + text;
        UpdateToolTip();

        if (state != _state || _statusIcon == null)
        {
            _state = state;
            UpdateIcon();
        }
    }

    private Drawing.Color? _iconColor;

    /// <summary>
    /// The dot: green/yellow/red/grey for the registration; orange (as the "Nicht stören" button) while registered
    /// with "Nicht stören" on, because then calls stay silent.
    /// </summary>
    private void UpdateIcon()
    {
        var color = _state switch
        {
            RegistrationState.Registered when _dndText != null => Drawing.Color.FromArgb(239, 108, 0),
            RegistrationState.Registered => Drawing.Color.FromArgb(67, 160, 71),
            RegistrationState.Registering => Drawing.Color.FromArgb(255, 193, 7),
            RegistrationState.Failed => Drawing.Color.FromArgb(229, 57, 53),
            _ => Drawing.Color.Gray,
        };
        if (color == _iconColor && _statusIcon != null) return;
        _iconColor = color;
        var old = _statusIcon;
        _statusIcon = CreateStatusIcon(color);
        _taskbarIcon.Icon = _statusIcon;
        old?.Dispose();
    }

    /// <summary>Shows the "Nicht stören" state (null = off) in the menu and the tooltip.</summary>
    public void SetDoNotDisturb(string? text)
    {
        _dndText = text;
        _dndMenu.Header = text == null ? "Nicht stören" : "🔕 " + text;
        _dndMenu.FontWeight = text == null ? FontWeights.Normal : FontWeights.SemiBold;
        _dndMenu.Visibility = _dnd.Allowed ? Visibility.Visible : Visibility.Collapsed;
        UpdateToolTip();
        UpdateIcon();
    }

    private void UpdateToolTip()
    {
        var text = _dndText == null ? _registrationText : _registrationText + "\n" + _dndText;
        _taskbarIcon.ToolTipText = text.Length > 127 ? text[..126] + "…" : text;
    }

    public void ShowInfo(string title, string text) =>
        _taskbarIcon.ShowNotification(title, text, NotificationIcon.Info, sound: false);

    private Drawing.Icon CreateStatusIcon(Drawing.Color color)
    {
        var size = _baseIcon.Size;
        using var bitmap = new Drawing.Bitmap(size.Width, size.Height);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.DrawIcon(_baseIcon, new Drawing.Rectangle(0, 0, size.Width, size.Height));
            int d = Math.Max(6, size.Width / 2);
            var rect = new Drawing.Rectangle(size.Width - d, size.Height - d, d - 1, d - 1);
            using var brush = new Drawing.SolidBrush(color);
            using var pen = new Drawing.Pen(Drawing.Color.White, Math.Max(1, size.Width / 16f));
            g.FillEllipse(brush, rect);
            g.DrawEllipse(pen, rect);
        }

        var handle = bitmap.GetHicon();
        try
        {
            return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Opening folder {Path} failed.", path);
        }
    }

    public void Dispose()
    {
        _taskbarIcon.Dispose();
        _statusIcon?.Dispose();
        _baseIcon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
