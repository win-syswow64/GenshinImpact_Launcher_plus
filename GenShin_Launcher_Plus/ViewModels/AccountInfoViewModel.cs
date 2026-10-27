using System;
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class AccountInfoViewModel : ObservableObject
{
    private readonly string _gameBiz;
    private readonly string _root;
    private readonly Func<string> _activeBiz;
    private readonly Func<string, string?> _capture;
    private readonly Action _changed;
    private string? _fileName;
    private string _nickname;
    private string _uid;
    private string _status;

    public AccountInfoViewModel(string gameBiz, UserListModel? account, string root,
        Func<string> activeBiz, Func<string, string?> capture, Action changed)
    {
        _gameBiz = gameBiz;
        _root = Path.GetFullPath(root);
        _activeBiz = activeBiz;
        _capture = capture;
        _changed = changed;
        _fileName = string.IsNullOrWhiteSpace(account?.UserName) ? null : account.UserName;
        _nickname = account?.DisplayName ?? string.Empty;
        _uid = account?.Uid ?? string.Empty;
        _status = _fileName is null ? "当前登录的账号未保存" : "账号信息已保存";
        SaveCommand = new RelayCommand(Save);
        DeleteCommand = new RelayCommand(Delete, () => _fileName != null);
    }

    public string Nickname { get => _nickname; set => SetProperty(ref _nickname, value); }
    public string Uid { get => _uid; set => SetProperty(ref _uid, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public ICommand SaveCommand { get; }
    public ICommand DeleteCommand { get; }

    private string? SavedPath()
    {
        if (_fileName is null || Path.GetFileName(_fileName) != _fileName) return null;
        return Path.Combine(_root, _fileName);
    }

    private void Save()
    {
        if (_activeBiz() != _gameBiz) { Status = "游戏已切换，请重新打开账号信息。"; return; }
        if (string.IsNullOrWhiteSpace(Nickname)) { Status = "请输入昵称。"; return; }
        if (!string.IsNullOrEmpty(Uid) && !System.Text.RegularExpressions.Regex.IsMatch(Uid, "^[0-9]+$"))
        { Status = "UID 只能包含数字。"; return; }
        try
        {
            var path = SavedPath();
            var content = path != null && File.Exists(path) ? File.ReadAllText(path) : _capture(Nickname.Trim());
            var model = string.IsNullOrWhiteSpace(content) ? null : JsonConvert.DeserializeObject<RegistryModel>(content);
            if (model is null || string.IsNullOrWhiteSpace(model.MIHOYOSDK_ADL_PROD) || model.MIHOYOSDK_ADL_PROD == "null")
            { Status = "未检测到登录信息，请先登录游戏。"; return; }
            if (!string.IsNullOrEmpty(model.GameBiz) && model.GameBiz != _gameBiz)
            { Status = "账号不属于当前游戏和服务器。"; return; }
            model.Name = Nickname.Trim();
            model.Uid = Uid.Trim();
            model.GameBiz = _gameBiz;
            model.SavedAt = DateTimeOffset.Now.ToString("O");
            _fileName ??= UserDataService.BuildAccountFileName(_gameBiz, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            File.WriteAllText(SavedPath()!, JsonConvert.SerializeObject(model));
            Status = "账号信息已保存";
            ((RelayCommand)DeleteCommand).NotifyCanExecuteChanged();
            _changed();
        }
        catch (Exception) { Status = "保存失败，请检查账户目录是否可写。"; }
    }

    private void Delete()
    {
        if (_activeBiz() != _gameBiz) { Status = "游戏已切换，请重新打开账号信息。"; return; }
        try
        {
            var path = SavedPath();
            if (path is null) return;
            File.Delete(path);
            _fileName = null;
            Status = "已删除保存的信息，游戏当前登录不受影响";
            ((RelayCommand)DeleteCommand).NotifyCanExecuteChanged();
            _changed();
        }
        catch (Exception) { Status = "删除失败，请检查账户目录是否可写。"; }
    }
}
