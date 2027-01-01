using System.Windows.Controls;
using System.Windows.Input;

namespace VRAirBridge.App.Ui.Views;

/// <summary>The simple view (on/off button, name and password, devices) and its short settings page.</summary>
public partial class SimpleView : UserControl
{
    public SimpleView() => InitializeComponent();

    /// <summary>Puts the caret in the hotspot name box of the settings page.</summary>
    internal void FocusName()
    {
        NameBox.BringIntoView();
        NameBox.Focus();
        Keyboard.Focus(NameBox);
        NameBox.SelectAll();
    }
}
