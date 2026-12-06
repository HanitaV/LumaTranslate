using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LumaTranslate_WinUI.Views;

public sealed partial class HelpGuidePage : Page
{
    public HelpGuidePage()
    {
        InitializeComponent();
    }

    private async void LaunchEditorFromGuideBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.OpenLayoutEditorAsync();
        }
    }

    private void BackToTranslateBtn_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToTab("translate");
    }
}
