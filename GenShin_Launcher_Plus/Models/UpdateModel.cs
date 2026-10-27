namespace GenShin_Launcher_Plus.Models
{
    public class UpdateModel
    {
        public string Version { get; set; }
        public string Title { get; set; }
        public string Content { get; set; }
        public string DownloadUrl { get; set; }
        public string GlobalDownloadUrl { get; set; }
        public string PkgVersion { get; set; }
        public bool RequisiteUpdate { get; set; }

        /// <summary>Optional file level manifest. When present the launcher uses the
        /// diff based path; otherwise the published package is used as before.</summary>
        public string ManifestUrl { get; set; }

        /// <summary>Optional SHA-256 of the published package; empty means the channel
        /// does not sign its packages, which is reported instead of assumed.</summary>
        public string PackageHash { get; set; }
    }

    public class PkgUpdataModel
    {
        public string PkgVersion { get; set; }
    }

    public class BackgroundModel
    {
        public string BackgroundUrl { get; set; }
    }
    public class NoticeModel
    {
        public int Code { get; set; }
        public string NoticeMsg { get; set; }
    }
}
