using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Claudome.Transport;
namespace ClaudeSetup;

public sealed partial class SetupWindow
{
    private void OpenSharedDriveDialog()
    {
        if (ActivateToolWindow(ToolWindowKind.SharedDrive)) return;
        try
        {
#if CLAUDOME_SHARED_DRIVE_FIXTURE
            var runtime=isolatedSharedDriveRuntime??SharedDriveRuntime.Current;
#else
            var runtime=SharedDriveRuntime.Current;
#endif
            var panel=new StackPanel{Margin=new Thickness(22)};
            var dialog=new Window{Title="Claudome 共享磁盘",Name="SharedDriveDialog",Width=680,Height=620,MinWidth=540,MinHeight=400,
                Background=ModalSurface,Foreground=Ink,FontFamily=FontFamily,Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
            var status=Text("",12);status.TextWrapping=TextWrapping.Wrap;
            var grants=new StackPanel();
            var location=Text("",11);location.TextWrapping=TextWrapping.Wrap;
            bool preparing=false;
            var openHost=Action("打开宿主共享盘",(_,_)=>
            {
                try
                {
                    using var verified=runtime.OpenFolder();
                    Process.Start(new ProcessStartInfo(runtime.Files!){UseShellExecute=true});
                }
                catch(Exception ex){status.Text="无法打开共享文件夹："+Redaction.SafeError(ex);}
            });
            void Refresh()
            {
                string? issue=runtime.FolderIssue();
                location.Text=runtime.Files??"首次授权时，在当前任务目录内自动新建专用文件夹。";
                openHost.IsEnabled=!preparing&&runtime.Files is not null&&issue is null;
                status.Text=issue??((runtime.Enabled?"共享已开启":"共享已关闭")+"。获授权的虚拟机访问同一个本机文件夹。");
                grants.Children.Clear();
                foreach(var grant in runtime.Grants)
                {
                    var row=new WrapPanel{Orientation=Orientation.Horizontal};
                    row.Children.Add(Text(grant.VmId+(grant.VmId==state.VmId?"（当前任务）":""),11));
                    row.Children.Add(Action("撤销授权",(_,_)=>{try{runtime.Revoke(grant.VmId);Refresh();}catch(Exception ex){Notice(Redaction.SafeError(ex));}}));
                    row.IsEnabled=!preparing;grants.Children.Add(row);
                }
            }
            panel.Children.Add(Text("Claudome 共享磁盘",22,false));
            panel.Children.Add(Text("宿主和获授权的来宾读写同一份文件；断网仍可用。",12));
            panel.Children.Add(Text("只有下方专用文件夹会共享。获授权的虚拟机可读取、修改和删除其中的文件。",12));
            panel.Children.Add(openHost);
            panel.Children.Add(location);
            panel.Children.Add(Text("已有任务：载入任务并启动原虚拟机，然后授权。无需重建、重装或替换虚拟磁盘。",12));
            panel.Children.Add(Action("授权并加装共享盘",async (_,_)=>
            {
                if (busy || enteringWorkspace || shuttingDownVm || recoveringDisplay || SharingOperationActive)
                {
                    status.Text = "请等待当前操作完成，再添加共享盘。";
                    return;
                }
                if(state.Options.PlatformId!="hyperv"||!Guid.TryParse(state.VmId,out _)){Notice("请先载入已创建的 Hyper-V 任务。");return;}
                var credentials=new Secrets{VmPassword=CurrentGuestPassword(),VmMicrosoftAddress=guestMicrosoftAddress};
                if(!state.Options.HasUsableGuestPassword(credentials.VmPassword)&&state.Options.Remember&&SecretStore.Load(state) is {} saved)credentials=saved;
                if(!state.Options.HasUsableGuestPassword(credentials.VmPassword)){Notice("请先填写或同步当前虚拟机的 Windows 密码。");return;}
                var target=state;
                preparing = preparingSharedDrive = true;
                UpdateSharingOperationUi();
                status.Text="正在准备本机文件通道和来宾共享盘…";
                foreach(var button in panel.Children.OfType<Button>())button.IsEnabled=false;
                grants.IsEnabled=false;
                SharedDriveGrant? grant=null;
                try
                {
                    using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
                    await using var backend=new HyperV();
                    if (!await backend.IsRunning(target,timeout.Token))
                        throw new SetupException("请先启动当前虚拟机并登录 Windows，再回来添加共享盘。");
                    var readiness=await backend.ReadGuestStatus(target,credentials,timeout.Token);
                    if (readiness!=HyperVGuestStatus.Ready)
                        throw new SetupException(HyperV.DescribeGuestStatus(readiness)+"。请确认原虚拟机的 Windows 已登录且管理连接就绪。");
                    runtime.EnsureFolder(target.Options.Root);
                    var service=SharedDriveProtocol.ServiceId(Guid.Parse(target.VmId));
                    await backend.RegisterSharedDriveService(target,service,timeout.Token);
                    grant=runtime.Authorize(target.VmId,target.Options.WorkspaceId);
                    await PrepareSharedDriveGuest(backend,target,credentials,grant,timeout.Token);
                    Refresh();status.Text+=" 来宾登录后可在资源管理器打开“Claudome 共享”。";
                }
                catch(Exception ex)
                {
                    string prefix=grant is null?"准备未完成，未添加授权：":"准备未完成，本次授权已撤销：";
                    if(grant is not null)try{runtime.Revoke(grant.VmId);}catch(Exception revokeError)
                    {prefix="准备未完成，访问已断开，但撤销未能保存；请勿重启程序，先重试撤销。"+Redaction.SafeError(revokeError)+"。";}
                    Refresh();status.Text=prefix+Redaction.SafeError(ex);
                }
                finally
                {
                    preparing = preparingSharedDrive = false;
                    UpdateSharingOperationUi();
                    foreach(var button in panel.Children.OfType<Button>())button.IsEnabled=true;
                    foreach(var row in grants.Children.OfType<StackPanel>())row.IsEnabled=true;
                    grants.IsEnabled=true;
                    openHost.IsEnabled=runtime.Files is not null&&runtime.FolderIssue() is null;
                }
            }));
            panel.Children.Add(Action("开启已有授权",(_,_)=>{try{runtime.SetEnabled(true);Refresh();}catch(Exception ex){Notice(Redaction.SafeError(ex));}}));
            panel.Children.Add(Action("关闭所有共享访问",(_,_)=>{try{runtime.SetEnabled(false);Refresh();}catch(Exception ex){Notice(Redaction.SafeError(ex));}}));
            panel.Children.Add(status);panel.Children.Add(Text("已授权虚拟机",14));panel.Children.Add(grants);
            panel.Children.Add(Action("关闭",(_,_)=>dialog.Close()));
            dialog.Closing+=(_,args)=>{if(preparing)args.Cancel=true;};
            Refresh();
            ShowToolWindow(ToolWindowKind.SharedDrive, dialog);
        }
        catch(Exception ex){Notice("共享磁盘暂不可用："+Redaction.SafeError(ex));}
    }

    internal static async Task PrepareSharedDriveGuest(HyperV backend,SessionState target,Secrets credentials,SharedDriveGrant grant,CancellationToken token)
    {
        if(grant.WorkspaceId.Length!=32 || !grant.WorkspaceId.All(c=>c is (>='0' and <='9') or (>='a' and <='f')))throw new SetupException("共享盘任务标识无效。");
        string dir=@"C:\ProgramData\ClaudomeSharedDrive\"+grant.WorkspaceId;
        await backend.PrepareSharedDriveDirectory(target,credentials,token);
        SecretStore.RestrictDirectory(target.Options.Private);
        using var script=new PrivateFile(target.Options.Private,Catalog.EmbeddedText("SharedDriveInstall.ps1"),".ps1");
        var installer=dir+@"\SharedDriveInstall.ps1";
        const string bootstrapPowerShell=@"C:\ProgramData\ClaudeBootstrap\pwsh\pwsh.exe";
        await backend.CopyTo(target,credentials,script.FileName,installer,token);
        await backend.GuestRun(target,credentials,bootstrapPowerShell,
            ["-NoLogo","-NoProfile","-File",installer,"-Directory",dir,"-UserName",target.Options.UserName,
                "-StopOnly","-VmId",grant.VmId,"-WorkspaceId",grant.WorkspaceId],token,35);
        var inventory=new List<object>();
        var expectedHashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var name in new[]{"ClaudomeGuestDrive.exe","winfsp-2.1.25156.msi"})
        {
            var data=Catalog.EmbeddedBytes(name);var local=Path.Combine(target.Options.Private,"share-"+name);File.WriteAllBytes(local,data);
            var sha=Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();inventory.Add(new{name,sha256=sha});expectedHashes[name]=sha;
            await backend.CopyVerifiedResource(target,credentials,local,dir+"\\"+name,new Resource("shared-drive",name,name,"",sha,data.Length,"WinFsp FLOSS exception / project MIT"),token);
        }
        using var config=new PrivateFile(target.Options.Private,JsonSerializer.Serialize(grant),".json");
        using var manifest=new PrivateFile(target.Options.Private,JsonSerializer.Serialize(inventory),".json");
        await backend.CopyTo(target,credentials,config.FileName,dir+@"\grant.json",token);
        await backend.CopyTo(target,credentials,manifest.FileName,dir+@"\resources.json",token);
        await backend.GuestRun(target,credentials,bootstrapPowerShell,
            ["-NoLogo","-NoProfile","-File",installer,"-Directory",dir,"-UserName",target.Options.UserName,
                "-ExpectedExeSha256",expectedHashes["ClaudomeGuestDrive.exe"],"-ExpectedMsiSha256",expectedHashes["winfsp-2.1.25156.msi"]],token,180);
    }
}
