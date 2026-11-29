using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Threading;
using Claudome.Transport;
namespace ClaudeSetup;

internal static class SharedDriveLiveFixture
{
    // Explicit test entry point: never opens a daily task or the production shared root.
    public static async Task<int> Run(string directory)
    {
        directory=Path.GetFullPath(directory);
        var expected=Path.GetFileName(directory) == "task-folder-verification" ? Path.GetDirectoryName(directory)! : directory;
        if (!Path.GetFileName(expected).StartsWith("Claudome_0.5.2_隔离验收_", StringComparison.Ordinal)) return 2;
        using var input=JsonDocument.Parse(File.ReadAllText(Path.Combine(expected,"test-vm.json")));
        var data=input.RootElement;
        if(data.GetProperty("vmName").GetString()!="Claudome-052-TestA")return 2;
        Paths.RejectLinks(directory);
        SecretStore.RestrictDirectory(directory);
        using var runtime=new SharedDriveRuntime(Path.Combine(directory,"host-broker"));
        string task=Path.Combine(directory,"fixture-task");
        Directory.CreateDirectory(task);
        runtime.EnsureFolder(task);
        var grant=runtime.Authorize(data.GetProperty("vmId").GetString()!,data.GetProperty("workspaceId").GetString()!);
        File.WriteAllText(Path.Combine(directory,"test-grant.json"),JsonSerializer.Serialize(grant));
        File.WriteAllText(Path.Combine(directory,"host-ready.json"),JsonSerializer.Serialize(new{files=runtime.Files,serviceId=grant.ServiceId,utc=DateTime.UtcNow}));
        var until=DateTime.UtcNow.AddHours(2);
        while(DateTime.UtcNow<until&&!File.Exists(Path.Combine(directory,"stop-host")))
        {
            var control=Path.Combine(directory,"host-control.json");
            if(File.Exists(control))
            {
                using var doc=JsonDocument.Parse(File.ReadAllText(control));
                var action=doc.RootElement.GetProperty("action").GetString();
                var vm=doc.RootElement.TryGetProperty("vmId",out var id)?id.GetString()!:grant.VmId;
                if(action=="revoke")runtime.Revoke(vm);
                else if(action=="disable")runtime.SetEnabled(false);
                else if(action=="enable")runtime.SetEnabled(true);
                else if(action=="authorize")
                {
                    string workspace=doc.RootElement.GetProperty("workspaceId").GetString()!;
                    var additional=runtime.Authorize(vm,workspace);
                    File.WriteAllText(Path.Combine(directory,"additional-grant.json"),JsonSerializer.Serialize(additional));
                }
                File.Delete(control);
                File.WriteAllText(Path.Combine(directory,"host-control-done.json"),JsonSerializer.Serialize(new{action,vmId=vm,utc=DateTime.UtcNow}));
            }
            await Task.Delay(250);
        }
        return 0;
    }
}

public sealed partial class SetupWindow
{
    // A real SetupWindow, product task loader, product buttons and Hyper-V backend.
    // Compile only into the local fixture build; never touch the customer's share broker.
    private SharedDriveRuntime? isolatedSharedDriveRuntime;
    internal static int RunSharedDriveProductUiFixture(string directory)
    {
        var expected=Path.GetFullPath(directory);
        if (!Path.GetFileName(expected).StartsWith("Claudome_0.5.2_隔离验收_", StringComparison.Ordinal)) return 2;
        var workspace=Path.Combine(expected,"product-ui-workspace");
        var report=Path.Combine(workspace,"product-ui-result.json");
        Paths.RejectLinks(workspace);
        using var input=JsonDocument.Parse(File.ReadAllText(Path.Combine(expected,"test-vm.json")));
        var meta=input.RootElement;
        var saved=JsonFile.Read<SessionState>(Path.Combine(workspace,"setup-state.json"));
        if(!ProductProfile.IsHyperVStandalone||saved.Options.PlatformId!="hyperv"||
            saved.Options.Root!=workspace||saved.Options.VmName!="Claudome-052-TestA"||
            saved.VmId!=meta.GetProperty("vmId").GetString()||saved.Options.WorkspaceId!=meta.GetProperty("workspaceId").GetString())return 2;
        using var runtime=new SharedDriveRuntime(Path.Combine(workspace,"private","product-ui-broker"));
        var app=new Application();
        var window=new SetupWindow(restoreTask:false){isolatedSharedDriveRuntime=runtime,Title="Claudome 0.5.2 · 隔离测试 TestA"};
        const string dialogName="Claudome 共享磁盘";
        void Record(string stage,bool? passed=null,string? error=null)=>JsonFile.Write(report,new{stage,passed,error,vm=saved.Options.VmName,files=runtime.Files,utc=DateTime.UtcNow});
        static void Invoke(Button button)
        {
            if(!button.IsVisible||!button.IsEnabled)throw new SetupException("按钮不可用："+button.Content);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
        window.Loaded+=async (_,_)=>
        {
            try
            {
                Record("loading-existing-task");
                window.LoadTask(saved.Options.StatePath,loadSecrets:true,interactive:false);
                if(window.state.VmId!=saved.VmId||!window.state.Options.HasUsableGuestPassword(window.CurrentGuestPassword()))
                    throw new SetupException("隔离测试任务未加载或未取得测试登录资料。");
                await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var entry=Descendants<Button>(window.main).Single(x=>x.Content as string=="共享磁盘");
                Record("opening-product-shared-disk");
                Invoke(entry);
                Window? disk=null;
                for(int i=0;i<30&&disk is null;i++)
                {
                    await Task.Delay(100);
                    disk=app.Windows.OfType<Window>().SingleOrDefault(x=>x.Title==dialogName);
                }
                if(disk is null)throw new SetupException("产品共享磁盘对话框未打开。");
                Button Find(string title)=>Descendants<Button>(disk).Single(x=>x.Content as string==title);
                if(runtime.Grants.Count!=0||runtime.Enabled||
                    (runtime.Files is null&&Find("打开宿主共享盘").IsEnabled))
                    throw new SetupException("产品在授权前已开放来宾访问或初始化前开放了宿主入口。");
                Record("authorizing-existing-TestA");
                Invoke(Find("授权并加装共享盘"));
                await Task.Delay(300);
                var deadline=DateTime.UtcNow.AddMinutes(5);
                while(!Find("授权并加装共享盘").IsEnabled&&DateTime.UtcNow<deadline)await Task.Delay(250);
                if(!Find("授权并加装共享盘").IsEnabled)throw new TimeoutException("产品加装按钮未在超时前返回。");
                var expectedShare=Path.Combine(workspace,SharedDriveFiles.FolderName);
                var texts=Descendants<TextBlock>(disk).Select(b=>b.Text).Where(t=>!string.IsNullOrWhiteSpace(t)).ToArray();
                if(runtime.Files!=expectedShare||!runtime.Enabled||runtime.Grants.All(g=>g.VmId!=saved.VmId)||
                    !texts.Contains(expectedShare)||!texts.Any(t=>t.Contains("来宾登录后可在资源管理器打开",StringComparison.Ordinal)))
                    throw new SetupException("产品未完成共享授权："+string.Join(" | ",texts.Where(t=>t.Contains("未完成")||t.Contains("正在准备"))));
                Invoke(Find("打开宿主共享盘"));
                Record("product-shared-disk-authorized-and-opened",true);
            }
            catch(Exception ex){Record("product-ui-not-accepted",false,Redaction.SafeError(ex));}
        };
        return app.Run(window);
    }
}
