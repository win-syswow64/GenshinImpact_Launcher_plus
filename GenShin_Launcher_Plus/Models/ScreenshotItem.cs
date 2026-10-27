using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace GenShin_Launcher_Plus.Models
{
    public class ScreenshotItem : INotifyPropertyChanged
    {
        public string FilePath { get; }
        public string FileName { get; }
        public string FolderPath { get; }
        public string FolderName { get; }
        public DateTime SaveTime { get; }
        public long FileSize { get; }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }

        private BitmapImage? _thumbnail;
        public BitmapImage? Thumbnail
        {
            get => _thumbnail;
            private set
            {
                _thumbnail = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasThumbnail));
                OnPropertyChanged(nameof(PlaceholderVisible));
            }
        }

        public bool HasThumbnail => _thumbnail != null;
        public Visibility PlaceholderVisible => _thumbnail == null ? Visibility.Visible : Visibility.Collapsed;

        public ScreenshotItem(string filePath)
        {
            FilePath = filePath;
            FileName = Path.GetFileName(filePath);
            FolderPath = Path.GetDirectoryName(filePath) ?? string.Empty;
            FolderName = Path.GetFileName(FolderPath);
            try
            {
                var info = new FileInfo(filePath);
                SaveTime = info.LastWriteTime;
                FileSize = info.Exists ? info.Length : 0;
            }
            catch
            {
                SaveTime = DateTime.MinValue;
                FileSize = 0;
            }
        }

        public string FileSizeText => FileSize < 1024 * 1024
            ? $"{FileSize / 1024d:0.0} KB"
            : $"{FileSize / 1024d / 1024d:0.0} MB";

        public void LoadThumbnail(int decodeWidth)
        {
            if (_thumbnail != null) return;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(FilePath, UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = decodeWidth;
                bmp.EndInit();
                bmp.Freeze();
                Thumbnail = bmp;
            }
            catch
            {
                // Corrupt or locked file; skip silently.
            }
        }

        public void UnloadThumbnail()
        {
            Thumbnail = null;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
