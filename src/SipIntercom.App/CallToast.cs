using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;

namespace SipIntercom.App;

/// <summary>
/// Windows notification for a call while "Nicht stören" is on: instead of bringing the window to the front, a
/// silent toast with "Annehmen" and "Ablehnen". Clicking the toast itself opens the window.
/// </summary>
public sealed class CallToast
{
    private const string Tag = "call";
    private const string Group = "sipintercom";
    private readonly ILogger _logger;
    private bool _shown;

    /// <summary>Raised on a thread pool thread with "accept", "reject" or "open".</summary>
    public event Action<string>? Activated;

    public CallToast(ILogger logger)
    {
        _logger = logger;
        ToastNotificationManagerCompat.OnActivated += e =>
        {
            var args = ToastArguments.Parse(e.Argument);
            Activated?.Invoke(args.TryGetValue("action", out var action) ? action : "open");
        };
    }

    public void Show(string caller, string? dndText)
    {
        try
        {
            new ToastContentBuilder()
                .AddArgument("action", "open")
                .SetToastScenario(ToastScenario.IncomingCall)
                .AddText("Anruf: " + caller)
                .AddText(dndText ?? "Nicht stören ist an")
                .AddButton(new ToastButton().SetContent("Annehmen").AddArgument("action", "accept"))
                .AddButton(new ToastButton().SetContent("Ablehnen").AddArgument("action", "reject"))
                .AddAudio(new ToastAudio { Silent = true })
                .Show(toast =>
                {
                    toast.Tag = Tag;
                    toast.Group = Group;
                });
            _shown = true;
        }
        catch (Exception ex)
        {
            // Notifications can be switched off or blocked by policy; the call still shows in the window.
            _logger.LogWarning(ex, "Showing the call notification failed.");
        }
    }

    public void Remove()
    {
        if (!_shown) return;
        _shown = false;
        try
        {
            ToastNotificationManagerCompat.History.Remove(Tag, Group);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Removing the call notification failed.");
        }
    }
}
