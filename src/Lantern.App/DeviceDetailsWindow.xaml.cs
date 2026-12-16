using System.Windows;
using Lantern.App.ViewModels;

namespace Lantern.App;

public partial class DeviceDetailsWindow : Window
{
    public DeviceDetailsWindow(DeviceViewModel device)
    {
        ArgumentNullException.ThrowIfNull(device);
        InitializeComponent();
        DataContext = device;
        Title = $"{device.DisplayName} — SentryLAN device details";
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs eventArgs) => Close();
}
