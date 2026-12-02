using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Claudome.Transport;
using Fsp;
using FsInfo=Fsp.Interop.FileInfo;
using VolumeInfo=Fsp.Interop.VolumeInfo;

namespace Claudome.GuestDrive;
internal sealed class Rpc(NetworkStream stream) : IDisposable
{
    private readonly object gate=new();
    public bool Failed {get;private set;}
    public ShareReply Call(ShareRequest request) {
        lock(gate) {
            if(Failed)throw new IOException("共享连接已断开，请重新打开文件");
            try {
                using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                SharedDriveProtocol.Write(stream,request,cts.Token).GetAwaiter().GetResult();
                var reply=SharedDriveProtocol.Read<ShareReply>(stream,cts.Token).GetAwaiter().GetResult();
                if(reply.Error!=0)throw new Win32Exception(reply.Error);
                return reply;
            }catch(Win32Exception){throw;}catch{Failed=true;stream.Dispose();throw;}
        }
    }
    public void Dispose(){Failed=true;stream.Dispose();}
}
internal sealed class DriveFs(Rpc rpc, string? allowedUserSid = null) : FileSystemBase
{
    private sealed record Node(long Id);
    private readonly byte[] security=Security(allowedUserSid);
    private static byte[] Security(string? allowedUserSid){var sd=new RawSecurityDescriptor(SharedDriveMountPolicy.BuildVolumeSecuritySddl(allowedUserSid));var data=new byte[sd.BinaryLength];sd.GetBinaryForm(data,0);return data;}
    private static FsInfo Info(ShareEntry? entry) {
        if(entry is null)throw new IOException("share_info_missing");
        return new FsInfo {FileAttributes=entry.Attributes,FileSize=(ulong)entry.Size,AllocationSize=((ulong)entry.Size+4095)&~4095UL,
            CreationTime=(ulong)entry.Creation,LastAccessTime=(ulong)entry.Access,LastWriteTime=(ulong)entry.Write,ChangeTime=(ulong)entry.Write,
            IndexNumber=entry.IndexNumber};
    }
    private static long Id(object node)=>((Node)node).Id;
    private int Error(Exception ex)=>ex is Win32Exception w?NtStatusFromWin32((uint)w.NativeErrorCode):unchecked((int)0xC000009D);
    public override int ExceptionHandler(Exception ex)=>Error(ex);
    public override int GetVolumeInfo(out VolumeInfo info){info=default;try{var r=rpc.Call(new("volume"));info=new VolumeInfo{TotalSize=(ulong)r.Total,FreeSize=(ulong)r.Free};info.SetVolumeLabel("Claudome 共享");return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    public override int GetSecurityByName(string name,out uint attributes,ref byte[] descriptor){attributes=0;try{var r=rpc.Call(new("stat",Path:name));attributes=r.Entry!.Attributes;if(descriptor is not null)descriptor=security;return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    public override int GetSecurity(object node,object desc,ref byte[] descriptor){descriptor=security;return STATUS_SUCCESS;}
    public override int Open(string name,uint options,uint access,out object node,out object desc,out FsInfo info,out string normalized) {
        node=null!;desc=null!;info=default;normalized=name;
        try{
            var stat=rpc.Call(new("stat",Path:name));bool directory=(stat.Entry!.Attributes&0x10)!=0;
            var r=rpc.Call(new("open",Path:name,Access:access,Options:directory?1u:0u));node=new Node(r.Handle);info=Info(r.Entry);return STATUS_SUCCESS;
        }catch(Exception ex){return Error(ex);}
    }
    public override int Create(string name,uint options,uint access,uint attrs,byte[] sd,ulong allocation,out object node,out object desc,out FsInfo info,out string normalized){
        node=null!;desc=null!;info=default;normalized=name;
        try{var r=rpc.Call(new("create",Path:name,Access:access,Options:options&1));node=new Node(r.Handle);info=Info(r.Entry);return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}
    }
    public override void Close(object node,object desc){try{rpc.Call(new("close",Id(node)));}catch{}}
    public override void Cleanup(object node,object desc,string name,uint flags){
        if((flags&1)!=0)rpc.Call(new("delete",Id(node)));
        else {try{rpc.Call(new("flush",Id(node)));}catch(Win32Exception ex)when(ex.NativeErrorCode==5){}}
    }
    public override int Read(object node,object desc,IntPtr buffer,ulong offset,uint length,out uint transferred){
        transferred=0;try{
            while(transferred<length){int count=(int)Math.Min(length-transferred,SharedDriveProtocol.BlockSize);var r=rpc.Call(new("read",Id(node),Offset:checked((long)(offset+transferred)),Count:count));
                if(r.Count==0)break;Marshal.Copy(r.Data!,0,buffer+(int)transferred,r.Count);transferred+=(uint)r.Count;}
            return transferred==0&&length!=0?unchecked((int)0xC0000011):STATUS_SUCCESS;
        }catch(Exception ex){return Error(ex);}
    }
    public override int Write(object node,object desc,IntPtr buffer,ulong offset,uint length,bool append,bool constrained,out uint transferred,out FsInfo info){
        transferred=0;info=default;try{
            if(constrained){var current=rpc.Call(new("info",Id(node))).Entry!.Size;if(offset>=(ulong)current)return STATUS_SUCCESS;length=(uint)Math.Min(length,(ulong)current-offset);}
            while(transferred<length){int count=(int)Math.Min(length-transferred,SharedDriveProtocol.BlockSize);var data=new byte[count];Marshal.Copy(buffer+(int)transferred,data,0,count);
                var r=rpc.Call(new("write",Id(node),Offset:checked((long)(offset+transferred)),Data:data,Flag:append));transferred+=(uint)r.Count;info=Info(r.Entry);}
            if(length==0)info=Info(rpc.Call(new("info",Id(node))).Entry);return STATUS_SUCCESS;
        }catch(Exception ex){return Error(ex);}
    }
    public override int GetFileInfo(object node,object desc,out FsInfo info){info=default;try{info=Info(rpc.Call(new("info",Id(node))).Entry);return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    public override int Flush(object node,object desc,out FsInfo info){info=default;if(node is null)return STATUS_SUCCESS;try{info=Info(rpc.Call(new("flush",Id(node))).Entry);return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    public override int SetFileSize(object node,object desc,ulong size,bool allocation,out FsInfo info){info=default;try{
        if(allocation){var old=rpc.Call(new("info",Id(node)));if(size>=(ulong)old.Entry!.Size){info=Info(old.Entry);return STATUS_SUCCESS;}}
        info=Info(rpc.Call(new("size",Id(node),Offset:checked((long)size))).Entry);return STATUS_SUCCESS;
    }catch(Exception ex){return Error(ex);}}
    public override int Overwrite(object node,object desc,uint attributes,bool replace,ulong allocation,out FsInfo info)=>SetFileSize(node,desc,0,false,out info);
    public override int SetBasicInfo(object node,object desc,uint attrs,ulong creation,ulong access,ulong write,ulong change,out FsInfo info){info=default;try{info=Info(rpc.Call(new("basic",Id(node),Metadata:new("",attrs,0,unchecked((long)creation),unchecked((long)access),unchecked((long)write)))).Entry);return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    public override int CanDelete(object node,object desc,string name){try{rpc.Call(new("can-delete",Id(node)));return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    public override int Rename(object node,object desc,string oldName,string newName,bool replace){try{rpc.Call(new("rename",Id(node),Destination:newName,Flag:replace));return STATUS_SUCCESS;}catch(Exception ex){return Error(ex);}}
    private IEnumerable<ShareEntry> Entries(long handle,string marker){
        while(true){var page=rpc.Call(new("list",handle,Path:marker??"")).Entries!;foreach(var row in page)yield return row;if(page.Length<256)yield break;marker=page[^1].Name;}
    }
    public override bool ReadDirectoryEntry(object node,object desc,string pattern,string marker,ref object context,out string name,out FsInfo info){
        context??=Entries(Id(node),marker).GetEnumerator();var entries=(IEnumerator<ShareEntry>)context;
        if(entries.MoveNext()){name=entries.Current.Name;info=Info(entries.Current);return true;}
        name=null!;info=default;return false;
    }
}
internal static class Program
{
    private static void WriteStatus(string primaryDir,string? mirrorStatusPath,object payload) {
        var json=JsonSerializer.Serialize(payload);
        WriteAtomic(Path.Combine(primaryDir,"status.json"),json);
        if(!string.IsNullOrWhiteSpace(mirrorStatusPath) && !SharedDriveMountPolicy.HasReparsePointInHierarchy(mirrorStatusPath)) {
            var mirrorDir=Path.GetDirectoryName(mirrorStatusPath);
            if(!string.IsNullOrEmpty(mirrorDir) && Directory.Exists(mirrorDir)) WriteAtomic(mirrorStatusPath,json);
        }
    }
    private static void WriteAtomic(string destination,string content) {
        var tmp=destination+".new";
        File.WriteAllText(tmp,content);
        File.Move(tmp,destination,true);
    }
    public static async Task<int> Main(string[] args){
        if(args.Length is < 1 or > 3)return 2;
        var path=Path.GetFullPath(args[0]);
        if(!File.Exists(path) || SharedDriveMountPolicy.HasReparsePointInHierarchy(path) || new FileInfo(path).Length>8192)return 2;
        string? mirrorStatusPath=args.Length>=2 && !string.IsNullOrWhiteSpace(args[1]) ? Path.GetFullPath(args[1]) : null;
        if(mirrorStatusPath is not null && !string.Equals(Path.GetFileName(mirrorStatusPath),"status.json",StringComparison.OrdinalIgnoreCase))return 2;
        string? allowedUserSid=args.Length>=3 && !string.IsNullOrWhiteSpace(args[2]) ? new SecurityIdentifier(args[2].Trim()).Value : null;
        var primaryDir=Path.GetDirectoryName(path)!;
        var grant=JsonSerializer.Deserialize<SharedDriveGrant>(File.ReadAllBytes(path))!;
        if(!Guid.TryParse(grant.VmId,out _)||!Guid.TryParse(grant.ServiceId,out _)||Convert.FromBase64String(grant.Key).Length!=32)return 2;
        using var singleton=new Mutex(true,"Global\\ClaudomeSharedDrive-"+grant.WorkspaceId,out bool owner);if(!owner)return 0;
        using var shutdown=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;shutdown.Cancel();};
        AppDomain.CurrentDomain.ProcessExit+=(_,_)=>shutdown.Cancel();
        while(!shutdown.IsCancellationRequested){
            try{
                using var socket=new Socket((System.Net.Sockets.AddressFamily)34,SocketType.Stream,(ProtocolType)1);
                using(var connectTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(8))){using var cancel=connectTimeout.Token.Register(socket.Dispose);await Task.Run(()=>socket.Connect(new HyperVEndPoint(HypervisorSockets.Parent,Guid.Parse(grant.ServiceId))));}
                using var stream=new NetworkStream(socket,false);await SharedDriveProtocol.Authenticate(stream,grant,false,shutdown.Token);
                using var rpc=new Rpc(stream);
                var vol=rpc.Call(new("volume"));
                uint volumeSerial=vol.VolumeSerial;
                if(volumeSerial==0&&grant.WorkspaceId.Length>=8&&uint.TryParse(grant.WorkspaceId[..8],System.Globalization.NumberStyles.HexNumber,null,out var derived))volumeSerial=derived;
                if(volumeSerial==0)volumeSerial=0x434C444Du;
                using var host=new FileSystemHost(new DriveFs(rpc,allowedUserSid)){
                    SectorSize=512,SectorsPerAllocationUnit=8,MaxComponentLength=255,FileInfoTimeout=0,DirInfoTimeout=0,
                    CaseSensitiveSearch=false,CasePreservedNames=true,UnicodeOnDisk=true,PersistentAcls=true,NamedStreams=false,ReparsePoints=false,
                    VolumeSerialNumber=volumeSerial,FileSystemName="Claudome"};
                string? mount=SharedDriveMountPolicy.SelectMountPoint(DriveInfo.GetDrives().Select(d=>d.Name));
                int status=host.Mount(mount,Synchronized:true);if(status<0)throw new IOException("mount_failed_"+status.ToString("X8"));
                WriteStatus(primaryDir,mirrorStatusPath,new{state="mounted",drive=SharedDriveMountPolicy.NormalizeReportedDrive(host.MountPoint()),volumeSerial,distinctFileIds=true,mountMode="mountmgr",utc=DateTime.UtcNow});
                while(!rpc.Failed && !shutdown.IsCancellationRequested){await Task.Delay(3000,shutdown.Token);rpc.Call(new("ping"));}
            }catch(OperationCanceledException) when (shutdown.IsCancellationRequested){break;}catch(Exception ex){
                WriteStatus(primaryDir,mirrorStatusPath,new{state="disconnected",error=ex.GetType().Name,detail=ex.GetBaseException().GetType().Name,hresult=ex.GetBaseException().HResult,utc=DateTime.UtcNow});
            }
            if(!shutdown.IsCancellationRequested)try{await Task.Delay(5000,shutdown.Token);}catch(OperationCanceledException){}
        }
        return 0;
    }
}
