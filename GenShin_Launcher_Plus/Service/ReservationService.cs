using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Shell;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service;

public enum ReservationAvailabilityStatus
{
    Unknown,
    ReservationOpen,
    ComingSoon,
    Available,
    Unavailable,
}

public enum ReservationReminderChannel
{
    Launcher,
    Tray,
    Silent,
}

/// <summary>
/// A local reservation-follow record. The official reservation itself is
/// completed on the HoYoPlay page; this record only controls launcher reminders.
/// </summary>
public sealed class ReservationRecord
{
    public string GameBiz { get; set; } = string.Empty;
    public bool IsReminderEnabled { get; set; }
    public ReservationReminderChannel ReminderChannel { get; set; } = ReservationReminderChannel.Launcher;
    public string LastStatus { get; set; } = string.Empty;
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastOpenedAt { get; set; }
}

public sealed record ReservationRefreshResult(
    GameBiz GameBiz,
    string GameName,
    string ServerName,
    ReservationAvailabilityStatus Status,
    string StatusText,
    string Description,
    string? ReservationLink,
    bool IsReminderEnabled,
    ReservationReminderChannel ReminderChannel,
    bool ShouldNotify)
{
    public bool CanOpenReservation => !string.IsNullOrWhiteSpace(ReservationLink);
}

/// <summary>
/// Loads official availability/reservation information and stores the local
/// follow/reminder state. No account token is persisted or sent by this service.
/// </summary>
public sealed class ReservationService
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, ReservationRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    public ReservationService(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(UserDataLocation.Resolve(), "Reservations.json"));
        Load();
    }

    public IReadOnlyList<ReservationRecord> Records
    {
        get
        {
            lock (_gate)
                return _records.Values.Select(Clone).OrderBy(x => x.GameBiz, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public ReservationRecord? GetRecord(string gameBiz)
    {
        if (string.IsNullOrWhiteSpace(gameBiz)) return null;
        lock (_gate)
            return _records.TryGetValue(gameBiz, out var record) ? Clone(record) : null;
    }

    public ReservationRecord Follow(
        string gameBiz,
        ReservationReminderChannel channel,
        string? currentStatus = null)
    {
        if (string.IsNullOrWhiteSpace(gameBiz)) throw new ArgumentException("游戏标识不能为空。", nameof(gameBiz));
        lock (_gate)
        {
            if (!_records.TryGetValue(gameBiz, out var record))
            {
                record = new ReservationRecord { GameBiz = gameBiz };
                _records[gameBiz] = record;
            }

            record.IsReminderEnabled = true;
            record.ReminderChannel = channel;
            if (!string.IsNullOrWhiteSpace(currentStatus)) record.LastStatus = currentStatus;
            SaveLocked();
            return Clone(record);
        }
    }

    public void SetReminderChannel(string gameBiz, ReservationReminderChannel channel)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(gameBiz, out var record)) return;
            record.ReminderChannel = channel;
            SaveLocked();
        }
    }

    public void MarkOpened(string gameBiz)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(gameBiz, out var record)) return;
            record.LastOpenedAt = DateTimeOffset.UtcNow;
            SaveLocked();
        }
    }

    public bool Cancel(string gameBiz)
    {
        lock (_gate)
        {
            bool removed = _records.Remove(gameBiz);
            if (removed) SaveLocked();
            return removed;
        }
    }

    public async Task<ReservationRefreshResult> RefreshAsync(GameBiz biz, CancellationToken cancellationToken = default)
    {
        if (!biz.IsKnown())
            return CreateUnknown(biz, "当前游戏标识无效。", null, false, ReservationReminderChannel.Launcher);

        GameAvailabilityInfo? availability = await HoYoPlayApiService
            .GetGameAvailabilityAsync(biz.Value, cancellationToken).ConfigureAwait(false);
        if (availability is null)
            return CreateUnknown(biz, "暂时无法获取官方预约状态，请稍后重试。", null, false, ReservationReminderChannel.Launcher);

        ReservationAvailabilityStatus status = GetStatus(availability);
        GameReservationContent? content = status is ReservationAvailabilityStatus.ReservationOpen or ReservationAvailabilityStatus.ComingSoon
            ? await HoYoPlayApiService.GetGameReservationContentAsync(biz.Value, cancellationToken).ConfigureAwait(false)
            : null;
        string? link = NormalizeHttpUrl(availability.ReservationLink);
        string description = FirstNonEmpty(content?.Introduction, availability.Introduction, "官方暂未提供预约说明。");

        bool notify = false;
        ReservationRecord? record;
        lock (_gate)
        {
            _records.TryGetValue(biz.Value, out record);
            if (record is not null)
            {
                notify = record.IsReminderEnabled &&
                    status == ReservationAvailabilityStatus.Available &&
                    (record.LastStatus == nameof(ReservationAvailabilityStatus.ReservationOpen) ||
                     record.LastStatus == nameof(ReservationAvailabilityStatus.ComingSoon));
                record.LastStatus = status.ToString();
                record.LastCheckedAt = DateTimeOffset.UtcNow;
                SaveLocked();
                record = Clone(record);
            }
        }

        var profile = GameProfiles.FindById(biz.Game);
        return new ReservationRefreshResult(
            biz,
            profile?.DisplayName ?? biz.Game,
            GetServerName(biz),
            status,
            GetStatusText(status),
            description,
            link,
            record?.IsReminderEnabled == true,
            record?.ReminderChannel ?? ReservationReminderChannel.Launcher,
            notify);
    }

    public static ReservationAvailabilityStatus GetStatus(GameAvailabilityInfo availability)
    {
        if (availability.IsReservationEnabled) return ReservationAvailabilityStatus.ReservationOpen;
        if (availability.IsComingSoon) return ReservationAvailabilityStatus.ComingSoon;
        if (availability.IsAvailable) return ReservationAvailabilityStatus.Available;
        return ReservationAvailabilityStatus.Unavailable;
    }

    public static string GetStatusText(ReservationAvailabilityStatus status) => status switch
    {
        ReservationAvailabilityStatus.ReservationOpen => "可预约",
        ReservationAvailabilityStatus.ComingSoon => "即将上线",
        ReservationAvailabilityStatus.Available => "已上线",
        ReservationAvailabilityStatus.Unavailable => "暂不可用",
        _ => "获取失败",
    };

    public static string GetServerName(GameBiz biz) => biz.Server.ToLowerInvariant() switch
    {
        "cn" => "国服",
        "global" => "国际服",
        "bilibili" => "B服",
        "os" => "美服",
        "jp" => "日服",
        "kr" => "韩服",
        "asia" => "亚服",
        _ => biz.Server,
    };

    private static ReservationRefreshResult CreateUnknown(
        GameBiz biz,
        string description,
        string? link,
        bool reminder,
        ReservationReminderChannel channel)
    {
        var profile = GameProfiles.FindById(biz.Game);
        return new ReservationRefreshResult(
            biz,
            profile?.DisplayName ?? biz.Game,
            GetServerName(biz),
            ReservationAvailabilityStatus.Unknown,
            GetStatusText(ReservationAvailabilityStatus.Unknown),
            description,
            NormalizeHttpUrl(link),
            reminder,
            channel,
            false);
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return;
                var store = JsonConvert.DeserializeObject<ReservationStore>(AtomicJsonFile.Read(_path));
                foreach (var record in store?.Records ?? new List<ReservationRecord>())
                {
                    if (!string.IsNullOrWhiteSpace(record.GameBiz) && new GameBiz(record.GameBiz).IsKnown())
                        _records[record.GameBiz] = record;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to load reservation records: {ex.Message}", "Reservation");
                _records.Clear();
            }
        }
    }

    private void SaveLocked()
    {
        try
        {
            AtomicJsonFile.Write(_path, new ReservationStore
            {
                Records = _records.Values.Select(Clone).ToList(),
            });
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to save reservation records: {ex.Message}", "Reservation");
        }
    }

    private static ReservationRecord Clone(ReservationRecord source) => new()
    {
        GameBiz = source.GameBiz,
        IsReminderEnabled = source.IsReminderEnabled,
        ReminderChannel = source.ReminderChannel,
        LastStatus = source.LastStatus,
        LastCheckedAt = source.LastCheckedAt,
        LastOpenedAt = source.LastOpenedAt,
    };

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? string.Empty;

    private static string? NormalizeHttpUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))) return null;
        return uri.AbsoluteUri;
    }

    private sealed class ReservationStore
    {
        public int Version { get; set; } = 1;
        public List<ReservationRecord> Records { get; set; } = new();
    }
}
