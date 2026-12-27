using System.Windows;
using System.Windows.Controls;

namespace TagEverything.UI.Controls;

public partial class ViewModeSwitch : UserControl
{
    public static readonly DependencyProperty IsListViewProperty = DependencyProperty.Register(
        nameof(IsListView), typeof(bool), typeof(ViewModeSwitch), new PropertyMetadata(false));

    public bool IsListView
    {
        get => (bool)GetValue(IsListViewProperty);
        set => SetValue(IsListViewProperty, value);
    }

    public ViewModeSwitch() => InitializeComponent();

    private void CardView_Click(object sender, RoutedEventArgs e) => SetCurrentValue(IsListViewProperty, false);
    private void ListView_Click(object sender, RoutedEventArgs e) => SetCurrentValue(IsListViewProperty, true);
}
