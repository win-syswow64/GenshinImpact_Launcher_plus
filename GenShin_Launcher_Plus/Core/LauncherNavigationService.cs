using CommunityToolkit.Mvvm.ComponentModel;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;
using GenShin_Launcher_Plus.Views;
using System.Linq;

namespace GenShin_Launcher_Plus.Core
{
    /// <summary>
    /// Owns launcher route state and page construction for the main window.
    /// Keeping this outside the window view-model prevents feature commands
    /// from coupling themselves to individual WPF page constructors.
    /// </summary>
    public interface ILauncherNavigationService : System.ComponentModel.INotifyPropertyChanged
    {
        object? CurrentPage { get; }
        string CurrentSection { get; }
        void NavigateHome();
        void NavigateGameSettings();
        void OpenGameSettingsDialog();
        void NavigateProgramSettings();
        void NavigateUsers();
        void NavigateScreenshots();
        void NavigateCapture();
        void NavigateLibrary();
        void NavigateFeatures(string area);
        void OpenFeature(string destination);
        void RefreshGameContext(GameBiz biz);
        /// <summary>Opens the inert UI mock for a planned feature (no behaviour attached).</summary>
        void OpenFeaturePreview(string featureId);
    }

    public sealed class LauncherNavigationService : ObservableObject, ILauncherNavigationService
    {
        private object? _currentPage;
        public string CurrentSection { get; private set; } = "home";

        public object? CurrentPage
        {
            get => _currentPage;
            private set => SetProperty(ref _currentPage, value);
        }

        private void Show(object page, string section)
        {
            CurrentSection = section;
            CurrentPage = page;
            OnPropertyChanged(nameof(CurrentSection));
        }
        public void NavigateHome() => Show(new HomePage(), "home");
        public void NavigateGameSettings() => Show(new SettingPage(), "game-settings");
        public void OpenGameSettingsDialog()
        {
            var dialog = new GameSettingsWindow();
            System.Windows.Window? owner = null;
            foreach (System.Windows.Window window in System.Windows.Application.Current.Windows)
            {
                if (window is global::GenShin_Launcher_Plus.MainWindow mainWindow)
                {
                    owner = mainWindow;
                    break;
                }
            }

            if (owner is not null)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner;
                dialog.ShowDialog();
            }
            else
            {
                dialog.Show();
            }
        }
        public void NavigateProgramSettings() => Show(new SettingPage(3), "app-settings");
        public void NavigateUsers() => Show(new UsersPage(), "accounts");
        public void NavigateScreenshots() => Show(new ScreenshotsPage(), "screenshots");
        public void NavigateCapture() => Show(new ScreenshotToolsPage(), "capture");
        public void NavigateLibrary()
        {
            var biz = App.Current.DataModel.ActiveBiz;
            if (SupportsGacha(biz)) Show(new GachaPlusPage(), "library");
            else Show(new TimePlusPage(biz.Game), "library");
        }
        public void NavigateFeatures(string area)
        {
            _featureArea = "records";
            Show(new CommunityRecordsPage("records"), "records");
        }

        private string _featureArea = "tools";

        private static bool SupportsGacha(GameBiz biz) => LauncherFeatureCatalog.For(biz, "all").Any(x => x.Id == "gacha-plus");

        public void RefreshGameContext(GameBiz biz)
        {
            switch (CurrentPage)
            {
                case CommunityRecordsPage records:
                    var previous = (CommunityRecordsViewModel)records.DataContext;
                    var route = records.Route;
                    if (route.StartsWith("records-", System.StringComparison.Ordinal) && route != "records-monthly")
                        route = "records-" + biz.Game;
                    Show(new CommunityRecordsPage(route, previous.SelectedPage?.Kind, previous.SelectedAccount), "records");
                    break;
                case LibraryPage library when SupportsGacha(biz):
                    Show(new LibraryPage(library.SelectedTab), "library");
                    break;
                case LibraryPage or TimePlusPage:
                    Show(new TimePlusPage(biz.Game), "library");
                    break;
                case GachaPlusPage: NavigateLibrary(); break;
                case ScreenshotsPage: NavigateScreenshots(); break;
                case UsersPage: NavigateUsers(); break;
                case FeatureHubPage hub:
                    Show(new FeatureHubPage(hub.Area, OpenFeature, OpenFeaturePreview), CurrentSection);
                    break;
                case ReservationPage: OpenFeature("reservation"); break;
                case AuthPage: OpenFeature("auth"); break;
                case NoticesPage notices:
                    var category = ((NoticesPageViewModel)notices.DataContext).SelectedCategory?.Value;
                    Show(new NoticesPage(category), "tools");
                    break;
                case GraphicsPage: OpenFeature("graphics"); break;
                case BackgroundGalleryPage: OpenFeature("background-gallery"); break;
                case RuntimeToolsPage { DataContext: RuntimeToolsPageViewModel { Section: "cloud-gacha" } }:
                    OpenFeature(CloudGameLauncher.IsSupported(biz) ? "cloud-gacha" : "feature-hub");
                    break;
                case BeyondPage when biz.Game != "genshin": NavigateLibrary(); break;
                case BeyondPage: OpenFeature("beyond"); break;
            }
        }

        public void OpenFeaturePreview(string featureId)
        {
            // Planned features have no destination and no service: only the designed
            // screen is shown, inside the same navigation section as the directory.
            Show(new FeaturePreviewPage(featureId, () => NavigateFeatures(_featureArea)), _featureArea);
        }
        public void OpenFeature(string destination)
        {
            switch (destination)
            {
                case "home": NavigateHome(); break;
                case "accounts": NavigateUsers(); break;
                case "game-settings": NavigateGameSettings(); break;
                case "app-settings": NavigateProgramSettings(); break;
                case "feature-hub": Show(new FeatureHubPage("all", OpenFeature, OpenFeaturePreview), "tools"); break;
                case "reservation": Show(new ReservationPage(), "tools"); break;
                case "auth": Show(new AuthPage(), "tools"); break;
                case "notices": Show(new NoticesPage(), "tools"); break;
                case "screenshots": NavigateScreenshots(); break;
                case "capture": NavigateCapture(); break;
                case "gacha":
                case "gacha-plus": NavigateLibrary(); break;
                case "beyond": Show(new BeyondPage(), "beyond"); break;
                case "time-plus": Show(new TimePlusPage(), "library"); break;
                case "graphics": Show(new GraphicsPage(), "tools"); break;
                case "background-tasks": Show(new BackgroundTasksPage(), "tools"); break;
                case "time":
                case "cloud":
                    var biz = App.Current.DataModel.ActiveBiz;
                    Show(SupportsGacha(biz) ? new LibraryPage(destination == "cloud" ? 2 : 1) : new TimePlusPage(biz.Game), "library");
                    break;
                case "overlay":
                case "hotkeys":
                case "controller":
                case "cloud-gacha":
                    Show(new RuntimeToolsPage(destination), "tools");
                    break;
                case "background-gallery":
                    Show(new BackgroundGalleryPage(), "tools");
                    break;
                case "tray":
                case "protocol":
                case "backup":
                case "download-settings":
                case "toolbox":
                case "update":
                case "feedback":
                    Show(new ShellToolsPage(destination), "tools");
                    break;
                case "community":
                case "daily":
                case "records-genshin":
                case "records-starrail":
                case "records-zzz":
                case "records-monthly":
                case "self-query":
                    Show(new CommunityRecordsPage(destination), "records");
                    break;
            }
        }
    }
}
