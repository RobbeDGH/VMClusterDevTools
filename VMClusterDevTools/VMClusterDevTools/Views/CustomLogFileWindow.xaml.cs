using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VMClusterDevTools.Views;

public partial class CustomLogFileWindow : Window
{
    public CustomLogFileWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            PathBox.Focus();
            PathBox.SelectAll();
        };
    }

    public string FilePath => PathBox.Text.Trim();

    private void OpenButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not Button)
            DragMove();
    }
}
