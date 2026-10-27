using System;
using System.IO;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;

internal static class ReservationTests
{
    public static void Run(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-reservation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "Reservations.json");
            var service = new ReservationService(path);
            var followed = service.Follow(
                "genshin_cn",
                ReservationReminderChannel.Tray,
                nameof(ReservationAvailabilityStatus.ReservationOpen));

            check("Reservation follow enables local reminder", followed.IsReminderEnabled);
            check("Reservation follow stores channel and status",
                followed.ReminderChannel == ReservationReminderChannel.Tray &&
                followed.LastStatus == nameof(ReservationAvailabilityStatus.ReservationOpen));

            var loaded = new ReservationService(path);
            var persisted = loaded.GetRecord("genshin_cn");
            check("Reservation reminder persists across service instances",
                persisted?.IsReminderEnabled == true && persisted.ReminderChannel == ReservationReminderChannel.Tray);

            loaded.SetReminderChannel("genshin_cn", ReservationReminderChannel.Silent);
            check("Reservation channel changes persist",
                loaded.GetRecord("genshin_cn")?.ReminderChannel == ReservationReminderChannel.Silent);

            var open = new GameAvailabilityInfo(
                "genshin_cn", "LAUNCHER_GAME_DISPLAY_STATUS_RESERVATION_ENABLED", "https://example.com/reserve",
                "description", false, false, true);
            var comingSoon = new GameAvailabilityInfo(
                "genshin_cn", "LAUNCHER_GAME_DISPLAY_STATUS_COMING_SOON", null,
                null, false, true, false);
            var available = GameAvailabilityInfo.Available("genshin_cn");
            check("Reservation status maps official reservation state",
                ReservationService.GetStatus(open) == ReservationAvailabilityStatus.ReservationOpen);
            check("Reservation status maps coming soon state",
                ReservationService.GetStatus(comingSoon) == ReservationAvailabilityStatus.ComingSoon);
            check("Reservation status maps available state",
                ReservationService.GetStatus(available) == ReservationAvailabilityStatus.Available);
            check("Reservation server labels use game biz",
                ReservationService.GetServerName(new GameBiz("honkai3_jp")) == "日服");

            check("Reservation cancel removes local reminder",
                loaded.Cancel("genshin_cn") && loaded.Records.Count == 0);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
