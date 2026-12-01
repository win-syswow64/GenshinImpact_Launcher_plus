using System;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Service.Update;

namespace GenShin_Launcher_Plus.Service.IService
{
    public interface IUpdateService
    {
        bool UseGlobalSource { get; set; }
        Task ShowUpdateAsync(MainWindow main, bool manual = false);
        Task<UpdateCheckResult> CheckAsync(bool useGlobal = false, CancellationToken cancellationToken = default);
        Task<UpdateStageResult> StageAsync(UpdateCheckResult check, Action<long, long>? progress = null,
            CancellationToken cancellationToken = default);
        bool Apply(UpdateCheckResult check, string stagingDirectory, out string message);
    }
}
