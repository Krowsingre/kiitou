using System.Windows;
using System.Windows.Controls;

namespace Kiitou;

/// <summary>
/// A short message with up to three named choices. The first is the main action; the last is
/// always the way out and is chosen by Escape or closing the window.
/// </summary>
public partial class ChoiceDialog : Window
{
    /// <summary>The index of the choice made, or the last index when the window was closed.</summary>
    public int Chosen { get; private set; }

    public ChoiceDialog(string heading, string body, params string[] choices)
    {
        InitializeComponent();
        Heading.Text = heading;
        Body.Text = body;
        Chosen = choices.Length - 1;
        for (int i = 0; i < choices.Length; i++)
        {
            int index = i;
            var button = new Button
            {
                Content = choices[i],
                MinWidth = 90,
                Margin = new Thickness(i == choices.Length - 1 ? 0 : 0, 0, i == choices.Length - 1 ? 0 : 8, 0),
                Style = (Style)FindResource(i == 0 ? "AccentBtn" : "Btn"),
                IsDefault = i == 0,
                IsCancel = i == choices.Length - 1
            };
            button.Click += (_, _) =>
            {
                Chosen = index;
                DialogResult = true;
            };
            Buttons.Children.Add(button);
        }
    }

    /// <summary>Shows the dialog over <paramref name="owner"/> and returns the index chosen.</summary>
    public static int Ask(Window owner, string heading, string body, params string[] choices)
    {
        var dialog = new ChoiceDialog(heading, body, choices) { Owner = owner };
        dialog.ShowDialog();
        return dialog.Chosen;
    }
}
