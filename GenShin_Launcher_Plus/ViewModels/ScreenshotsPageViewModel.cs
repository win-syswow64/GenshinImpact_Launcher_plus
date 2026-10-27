using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Screenshot;

namespace GenShin_Launcher_Plus.ViewModels
{
    public class ScreenshotsPageViewModel : ObservableObject
    {
        private const int ThumbnailDecodeWidth = 240;
        private const int BufferGroups = 10;

        private readonly List<ScreenshotItem> _allItems = new();
        private readonly object _loadLock = new();
        private readonly ScreenshotLibraryService _libraryService;
        private int _thumbnailGeneration;
        private int _loadedRangeStart = -1;
        private int _loadedRangeEnd = -1;

        public ObservableCollection<ScreenshotDayGroup> Groups { get; } = new();
        public IReadOnlyList<ScreenshotItem> AllItems => _allItems;
        public IReadOnlyList<ScreenshotItem> SelectedItems => _allItems.Where(x => x.IsSelected).ToArray();

        private Visibility _isEmpty = Visibility.Collapsed;
        public Visibility IsEmpty { get => _isEmpty; set => SetProperty(ref _isEmpty, value); }

        private Visibility _isLoading = Visibility.Visible;
        public Visibility IsLoading { get => _isLoading; set => SetProperty(ref _isLoading, value); }

        private string _title = string.Empty;
        public string Title { get => _title; set => SetProperty(ref _title, value); }

        private string _backToolTip = string.Empty;
        public string BackToolTip { get => _backToolTip; set => SetProperty(ref _backToolTip, value); }

        private string _loadingText = string.Empty;
        public string LoadingText { get => _loadingText; set => SetProperty(ref _loadingText, value); }

        private string _emptyText = string.Empty;
        public string EmptyText { get => _emptyText; set => SetProperty(ref _emptyText, value); }

        private string _folderStatus = string.Empty;
        public string FolderStatus { get => _folderStatus; set => SetProperty(ref _folderStatus, value); }

        private ICommand? _backCommand;
        public ICommand? BackCommand { get => _backCommand; set => SetProperty(ref _backCommand, value); }

        public int ItemCount => _allItems.Count;
        private bool _isMultiSelect;
        public bool IsMultiSelect
        {
            get => _isMultiSelect;
            set
            {
                if (!SetProperty(ref _isMultiSelect, value)) return;
                if (!value)
                {
                    foreach (var item in _allItems) item.IsSelected = false;
                    NotifySelectionChanged();
                }
            }
        }
        public int SelectedCount => _allItems.Count(x => x.IsSelected);

        public ScreenshotsPageViewModel(ScreenshotLibraryService? libraryService = null)
        {
            _libraryService = libraryService ?? new ScreenshotLibraryService();
        }

        public async Task LoadScreenshotsAsync(string screenshotPath, System.Threading.CancellationToken ct = default)
            => await LoadScreenshotsAsync(new[] { screenshotPath }, ct).ConfigureAwait(true);

        public async Task LoadScreenshotsAsync(IEnumerable<string> screenshotPaths, System.Threading.CancellationToken ct = default)
        {
            IsLoading = Visibility.Visible;
            IsEmpty = Visibility.Collapsed;
            UnloadAll();
            Groups.Clear();
            _allItems.Clear();
            try
            {
                var items = await _libraryService.ScanAsync(screenshotPaths, ct);
                ct.ThrowIfCancellationRequested();
                _allItems.AddRange(items);
                RebuildGroups();
                IsEmpty = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                OnPropertyChanged(nameof(ItemCount));
                OnPropertyChanged(nameof(SelectedCount));
            }
            finally
            {
                IsLoading = Visibility.Collapsed;
            }
        }

        public void SetFolderStatus(IEnumerable<string> warnings, int folderCount)
        {
            var warningList = warnings.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
            FolderStatus = warningList.Length == 0
                ? $"{folderCount} 个图库目录 · 自动监听已开启"
                : $"{folderCount} 个图库目录 · {warningList.Length} 个路径不可用：{string.Join("；", warningList)}";
        }

        public int FindGroupIndex(DateTime date)
        {
            for (int i = 0; i < Groups.Count; i++)
                if (Groups[i].Date.Date == date.Date) return i;
            return -1;
        }

        public void ClearSelection()
        {
            foreach (var item in _allItems) item.IsSelected = false;
            NotifySelectionChanged();
        }

        public void NotifySelectionChanged()
        {
            OnPropertyChanged(nameof(SelectedItems));
            OnPropertyChanged(nameof(SelectedCount));
        }

        public ScreenshotItem? GetItemAt(int index)
            => index >= 0 && index < _allItems.Count ? _allItems[index] : null;

        public int GetIndex(ScreenshotItem item) => _allItems.IndexOf(item);

        private void RebuildGroups()
        {
            Groups.Clear();
            var grouped = _allItems
                .GroupBy(s => s.SaveTime.Date)
                .OrderByDescending(g => g.Key);

            foreach (var g in grouped)
            {
                var group = new ScreenshotDayGroup(g.Key, g.Count());
                foreach (var item in g)
                {
                    group.Items.Add(item);
                }
                Groups.Add(group);
            }
        }

        /// <summary>
        /// Update which day groups have their thumbnails loaded.
        /// centerGroupIndex: approximate center group from scroll position.
        /// </summary>
        public void UpdateVisibleRange(int centerGroupIndex, int totalGroups)
        {
            int start = Math.Max(0, centerGroupIndex - BufferGroups);
            int end = Math.Min(totalGroups - 1, centerGroupIndex + BufferGroups);

            if (start == _loadedRangeStart && end == _loadedRangeEnd) return;

            var prevStart = _loadedRangeStart;
            var prevEnd = _loadedRangeEnd;
            _loadedRangeStart = start;
            _loadedRangeEnd = end;

            // Unload groups outside new range
            if (prevStart >= 0)
            {
                for (int i = prevStart; i <= prevEnd; i++)
                {
                    if (i < start || i > end)
                    {
                        UnloadGroup(i);
                    }
                }
            }

            // Capture the UI-owned collection before leaving the dispatcher.
            var generation = _thumbnailGeneration;
            var visibleItems = Groups.Skip(start).Take(Math.Max(0, end - start + 1))
                .SelectMany(group => group.Items).ToArray();
            Task.Run(() =>
            {
                foreach (var item in visibleItems)
                {
                    lock (_loadLock)
                    {
                        if (generation != _thumbnailGeneration) return;
                        item.LoadThumbnail(ThumbnailDecodeWidth);
                    }
                }
            });
        }

        private void UnloadGroup(int groupIndex)
        {
            if (groupIndex < 0 || groupIndex >= Groups.Count) return;
            var group = Groups[groupIndex];
            foreach (var item in group.Items)
            {
                item.UnloadThumbnail();
            }
        }

        public void UnloadAll()
        {
            lock (_loadLock)
            {
                _thumbnailGeneration++;
                foreach (var item in _allItems)
                    item.UnloadThumbnail();
            }
            _loadedRangeStart = -1;
            _loadedRangeEnd = -1;
        }
    }
}
