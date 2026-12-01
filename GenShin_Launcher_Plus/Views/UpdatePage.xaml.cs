using System.Windows;
using System.Windows.Controls;
using GenShin_Launcher_Plus.ViewModels;
using GenShin_Launcher_Plus.Service.Update;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Views
{
    public partial class UpdatePage : UserControl
    {
        public UpdatePage(UpdateCheckResult release)
        {
            InitializeComponent();
            var model = App.Current.Services.CreateUpdatePageViewModel();
            model.Initialize(release);
            DataContext = model;
            Unloaded += (_, _) => model.Dispose();
            Loaded += (_, _) => MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        }

        private void SkipButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is UpdatePageViewModel { CanDismiss: true } && Parent is Panel panel)
            {
                panel.Children.Remove(this);
                App.Current.IsLoadUpdated = false;
            }
        }

        private void PackageButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is UpdatePageViewModel { HasPackageLink: true } model)
                FileHelper.OpenUrl(model.PackageUrl);
        }
    }
}
