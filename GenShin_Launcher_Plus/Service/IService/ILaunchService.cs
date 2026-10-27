using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service.IService
{
    public interface ILaunchService
    {
        Task RunGameAsync();
        Task<GenShin_Launcher_Plus.Models.GameLaunchResult> StartGameAsync(System.Threading.CancellationToken cancellationToken = default);
        bool IsGameRunning();
        void ReadUserList();
    }
}
