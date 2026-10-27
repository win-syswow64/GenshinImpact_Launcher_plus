using System;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json;

internal static class AccountInfoTests
{
    public static void Run(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-account-info-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string active = "genshin_cn";
            int changed = 0, captures = 0;
            var vm = new AccountInfoViewModel(active, null, root, () => active,
                name => { captures++; return JsonConvert.SerializeObject(new RegistryModel { Name = name, GameBiz = active, MIHOYOSDK_ADL_PROD = "fixture-login" }); },
                () => changed++);
            vm.SaveCommand.Execute(null);
            check("Empty nickname cannot save an account", captures == 0 && Directory.GetFiles(root).Length == 0);
            vm.Nickname = "Fixture"; vm.Uid = "abc";
            vm.SaveCommand.Execute(null);
            check("Invalid UID cannot save an account", captures == 0);
            vm.Uid = "123456789";
            vm.SaveCommand.Execute(null);
            string file = Directory.GetFiles(root).Single();
            var saved = JsonConvert.DeserializeObject<RegistryModel>(File.ReadAllText(file))!;
            check("Account editor saves nickname UID and login snapshot", saved.Name == "Fixture" && saved.Uid == "123456789" && saved.GameBiz == active && changed == 1);
            vm.Nickname = "Renamed"; vm.SaveCommand.Execute(null);
            check("Editing a saved account preserves its snapshot and identity", captures == 1 && Directory.GetFiles(root).Length == 1 && JsonConvert.DeserializeObject<RegistryModel>(File.ReadAllText(file))!.MIHOYOSDK_ADL_PROD == "fixture-login");
            active = "starrail_cn"; vm.DeleteCommand.Execute(null);
            check("Changing game prevents editing the previous account", File.Exists(file));
            active = "genshin_cn"; vm.DeleteCommand.Execute(null);
            check("Deleting saved information removes only its file", !File.Exists(file) && !vm.DeleteCommand.CanExecute(null) && changed == 3);
            var absent = new AccountInfoViewModel(active, null, root, () => active, _ => null, () => changed++);
            absent.Nickname = "No login"; absent.SaveCommand.Execute(null);
            check("Missing login cannot create a misleading saved account", Directory.GetFiles(root).Length == 0);
        }
        finally { Directory.Delete(root, true); }
    }
}
