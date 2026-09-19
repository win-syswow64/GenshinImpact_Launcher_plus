using CommunityToolkit.Mvvm.ComponentModel;
using GenShin_Launcher_Plus.Views;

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
        void NavigateProgramSettings();
        void NavigateUsers();
        void NavigateScreenshots();
        void NavigateLibrary();
        void NavigateFeatures(string area);
        void OpenFeature(string destination);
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
        public void NavigateProgramSettings() => Show(new SettingPage(3), "app-settings");
        public void NavigateUsers() => Show(new UsersPage(), "accounts");
        public void NavigateScreenshots() => Show(new ScreenshotsPage(), "screenshots");
        public void NavigateLibrary() => Show(new LibraryPage(), "library");
        public void NavigateFeatures(string area) => Show(new FeatureHubPage(area, OpenFeature), area == "records" ? "records" : "tools");
        public void OpenFeature(string destination)
        {
            switch (destination)
            {
                case "home": NavigateHome(); break;
                case "accounts": NavigateUsers(); break;
                case "game-settings": NavigateGameSettings(); break;
                case "app-settings": NavigateProgramSettings(); break;
                case "screenshots": NavigateScreenshots(); break;
                case "gacha": Show(new LibraryPage(0), "library"); break;
                case "time": Show(new LibraryPage(1), "library"); break;
                case "cloud": Show(new LibraryPage(2), "library"); break;
            }
        }
    }
}
