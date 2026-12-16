using System.Windows;
using System.Windows.Controls;
using SipIntercom.Core;

namespace SipIntercom.App;

/// <summary>The "Nicht stören" choices, the same in the window and in the notification area.</summary>
public static class DoNotDisturbMenu
{
    private static readonly (string Text, TimeSpan Duration)[] Durations =
    [
        ("30 Minuten", TimeSpan.FromMinutes(30)),
        ("1 Stunde", TimeSpan.FromHours(1)),
        ("2 Stunden", TimeSpan.FromHours(2)),
        ("4 Stunden", TimeSpan.FromHours(4)),
    ];

    /// <summary>Fills <paramref name="items"/> with the current state and the choices.</summary>
    public static void Fill(ItemCollection items, DoNotDisturb dnd)
    {
        items.Clear();
        var state = dnd.Describe();
        items.Add(new MenuItem
        {
            Header = state == null ? "🔔 Klingeln ist an" : "🔕 " + state,
            IsEnabled = false,
        });
        items.Add(new Separator());
        foreach (var (text, duration) in Durations)
        {
            items.Add(Item(text, () => dnd.EnableFor(duration)));
        }
        var untilOff = Item("Bis zum Ausschalten", dnd.EnableUntilOff);
        untilOff.IsChecked = dnd.Until == DateTime.MaxValue;
        items.Add(untilOff);
        if (state != null)
        {
            items.Add(new Separator());
            var off = Item("Ausschalten", dnd.Disable);
            off.FontWeight = FontWeights.SemiBold;
            items.Add(off);
        }
    }

    /// <summary>A context menu for a button in the window, opened below it.</summary>
    public static void Open(FrameworkElement target, DoNotDisturb dnd)
    {
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("DarkContextMenu"),
            PlacementTarget = target,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            VerticalOffset = 6,
        };
        Fill(menu.Items, dnd);
        menu.IsOpen = true;
    }

    private static MenuItem Item(string text, Action action)
    {
        var item = new MenuItem { Header = text };
        item.Click += (_, _) => action();
        return item;
    }
}
