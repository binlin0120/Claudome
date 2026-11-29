using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Claudome.Transport;
namespace ClaudeSetup;

internal sealed class SharedDriveRuntime : IDisposable
{
    internal sealed record Settings(bool Enabled,List<SharedDriveGrant> Grants,SharedDriveFiles.SharedFolder? Folder=null);
    internal static readonly string DefaultRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"Claudome","SharedDrive");
    private static SharedDriveRuntime? current;
    private readonly string home;
    public string? Files=>settings.Folder?.Path;
    private readonly FileStream ownership;
    private readonly Dictionary<string,ShareListener> listeners=new(StringComparer.OrdinalIgnoreCase);
    private Settings settings;
    public bool Enabled=>settings.Enabled&&listeners.Count>0;
    public IReadOnlyList<SharedDriveGrant> Grants=>settings.Grants.ToArray();
    public static SharedDriveRuntime Current=>current??=new(DefaultRoot);
    public static void Restore(){if(File.Exists(Path.Combine(DefaultRoot,"grants.bin"))) _=Current;}
    public static void Stop(){current?.Dispose();current=null;}
    internal SharedDriveRuntime(string home){
        this.home=home;SecretStore.RestrictDirectory(home);SharedDriveFiles.ValidateLocalRoot(home);
        ownership=new FileStream(Path.Combine(home,"broker.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var path=Path.Combine(home,"grants.bin");
        try{
            settings=File.Exists(path)?JsonSerializer.Deserialize<Settings>(SecretStore.Protect(File.ReadAllBytes(path),decrypt:true))!:new(false,[]);
            // A pre-release fixed ProgramData folder is deliberately not adopted or migrated.
            if(settings.Folder is null)settings=new(false,[]);
            if(settings.Grants.Count>16)throw new IOException("share_grant_limit");
            foreach(var grant in settings.Grants)ValidateGrant(grant);
            if(settings.Enabled&&settings.Grants.Count>0&&FolderIssue() is null)
                foreach(var grant in settings.Grants)Start(grant);
        }catch{StopListeners();ownership.Dispose();throw;}
    }
    private static void ValidateGrant(SharedDriveGrant grant){
        if(!Guid.TryParseExact(grant.VmId,"D",out var vm)||!Guid.TryParseExact(grant.WorkspaceId,"N",out _)||!Guid.TryParseExact(grant.Generation,"N",out _)||
            grant.ServiceId!=SharedDriveProtocol.ServiceId(vm).ToString("D")||Convert.FromBase64String(grant.Key).Length!=32)throw new IOException("share_grant_invalid");
    }
    private void Save(){
        var path=Path.Combine(home,"grants.bin");var bytes=SecretStore.Protect(JsonSerializer.SerializeToUtf8Bytes(settings));
        var tmp=path+".new";File.WriteAllBytes(tmp,bytes);File.Move(tmp,path,true);
    }
    private SharedDriveFiles.SharedFolder RequireFolder()=>settings.Folder??throw new SetupException("请先为一个任务授权并创建共享目录。");
    internal SharedDriveFiles OpenFolder()
    {
        var folder=RequireFolder();
        return new(folder.Path,folder.Identity);
    }
    public string? FolderIssue()
    {
        if(settings.Folder is null)return null;
        try{using var opened=OpenFolder();return null;}
        catch(Exception ex)when(ex is IOException or Win32Exception or UnauthorizedAccessException or ArgumentException)
        {return "原共享文件夹不可用。请恢复原文件夹；不会自动共享同名目录或其他位置。";}
    }
    internal void EnsureFolder(string workspace)
    {
        if(settings.Folder is not null){using var opened=OpenFolder();return;}
        var folder=SharedDriveFiles.CreateTaskFolder(workspace);
        var old=settings;settings=settings with{Folder=folder};
        try{Save();}catch{settings=old;throw;}
    }
    private void Start(SharedDriveGrant grant)=>listeners.Add(grant.VmId,new(RequireFolder(),grant));
    private void StopListeners(){foreach(var listener in listeners.Values)listener.Dispose();listeners.Clear();}
    public SharedDriveGrant Authorize(string vmId,string workspace){
        using var opened=OpenFolder();
        vmId=Guid.Parse(vmId).ToString("D");workspace=Guid.Parse(workspace).ToString("N");
        if(settings.Grants.Count>=16&&!settings.Grants.Any(g=>g.VmId==vmId))throw new SetupException("当前共享盘最多授权 16 台虚拟机。");
        var grant=new SharedDriveGrant(vmId,workspace,SharedDriveProtocol.ServiceId(Guid.Parse(vmId)).ToString("D"),Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),Guid.NewGuid().ToString("N"));
        ValidateGrant(grant);
        var list=settings.Grants.Where(g=>g.VmId!=vmId).ToList();list.Add(grant);
        var old=settings;
        // Change active endpoints before saving. If something fails, shut all endpoints
        // down rather than leave a partially applied grant active.
        if(listeners.Remove(vmId,out var listener))listener.Dispose();
        try{
            foreach(var g in list)if(!listeners.ContainsKey(g.VmId))Start(g);
            settings=settings with{Enabled=true,Grants=list};Save();
        }catch{StopListeners();settings=old;throw;}
        return grant;
    }
    public void Revoke(string vmId){
        if(listeners.Remove(vmId,out var listener))listener.Dispose();
        var old=settings;settings=settings with{Grants=settings.Grants.Where(g=>g.VmId!=vmId).ToList()};
        try{Save();}catch{settings=old;throw;}
    }
    public void SetEnabled(bool enabled){
        using var opened=enabled?OpenFolder():null;
        var old=settings;StopListeners();
        try{
            if(enabled)foreach(var grant in settings.Grants)Start(grant);
            settings=settings with{Enabled=enabled};Save();
        }catch{StopListeners();settings=old;throw;}
    }
    public void Dispose(){StopListeners();ownership.Dispose();}
    private sealed class ShareListener:IDisposable{
        private readonly Socket listener;
        private readonly CancellationTokenSource stopped=new();
        private readonly ConcurrentDictionary<int,Socket> clients=new();
        private readonly object operations=new();
        private readonly ConcurrentDictionary<int,SharedDriveFiles> openFiles=new();
        private int sequence;
        public ShareListener(SharedDriveFiles.SharedFolder folder,SharedDriveGrant grant){listener=HypervisorSockets.ListenHyperV(Guid.Parse(grant.ServiceId));_=Accept(folder,grant);}
        private async Task Accept(SharedDriveFiles.SharedFolder folder,SharedDriveGrant grant){
            try{while(!stopped.IsCancellationRequested){
                var socket=await listener.AcceptAsync(stopped.Token);
                if(clients.Count>=2||!HypervisorSockets.IsExpectedHyperVPeer(socket,grant.VmId)){socket.Dispose();continue;}
                var id=Interlocked.Increment(ref sequence);clients[id]=socket;_=Serve(socket,id,folder,grant);
            }}catch(OperationCanceledException){}catch(ObjectDisposedException){}catch(SocketException)when(stopped.IsCancellationRequested){}
        }
        private async Task Serve(Socket socket,int id,SharedDriveFiles.SharedFolder folder,SharedDriveGrant grant){
            try{
                using(socket)using(var stream=new NetworkStream(socket,false)){
                    await SharedDriveProtocol.Authenticate(stream,grant,true,stopped.Token);
                    using var files=new SharedDriveFiles(folder.Path,folder.Identity);
                    lock(operations){stopped.Token.ThrowIfCancellationRequested();openFiles[id]=files;}
                    while(!stopped.IsCancellationRequested){
                        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);timeout.CancelAfter(TimeSpan.FromSeconds(30));
                        var request=await SharedDriveProtocol.Read<ShareRequest>(stream,timeout.Token);
                        if(stopped.IsCancellationRequested)break;
                        ShareReply result;
                        lock(operations){stopped.Token.ThrowIfCancellationRequested();result=files.Execute(request);}
                        await SharedDriveProtocol.Write(stream,result,timeout.Token);
                    }
                }
            }catch(Exception ex)when(ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException or JsonException or Win32Exception){}
            finally{lock(operations){openFiles.TryRemove(id,out _);clients.TryRemove(id,out _);}}
        }
        public void Dispose(){lock(operations){stopped.Cancel();listener.Dispose();foreach(var socket in clients.Values)socket.Dispose();foreach(var files in openFiles.Values)files.Dispose();openFiles.Clear();}}
    }
}
