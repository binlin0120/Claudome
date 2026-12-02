using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Claudome.Transport;
namespace ClaudeSetup;

/// <summary>Parents are pinned without FILE_SHARE_DELETE for the lifetime of every open handle.
/// All final components open with OPEN_REPARSE_POINT; no truncate occurs before link validation.</summary>
internal sealed class SharedDriveFiles : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct NativeInfo {
        public uint Attributes;public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;
        public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out NativeInfo info);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle,int cls,IntPtr buffer,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool FlushFileBuffers(SafeFileHandle handle);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool LockFileEx(SafeFileHandle handle,uint flags,uint reserved,uint low,uint high,ref NativeOverlapped ov);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool CreateDirectoryW(string path,IntPtr security);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,System.Text.StringBuilder name,uint size,uint flags);
    private const uint Reparse=0x00200000,Backup=0x02000000;
    private readonly string root;
    private readonly Dictionary<long,OpenFile> handles=[];
    internal const string FolderName="Claudome 共享";
    internal sealed record FolderIdentity(uint Volume,ulong FileId,long Creation);
    internal sealed record SharedFolder(string Path,FolderIdentity Identity);
    private readonly List<SafeFileHandle> rootPins;
    private DateTime nextRootCheck;
    private long sequence;
    private bool disposed;
    private sealed class OpenFile(SafeFileHandle handle,List<SafeFileHandle> parents,string path,bool directory,uint access):IDisposable {
        public SafeFileHandle Handle=handle;public List<SafeFileHandle> Parents=parents;public string Path=path;public bool Directory=directory;public uint Access=access;
        public void Dispose(){Handle.Dispose();foreach(var p in Parents)p.Dispose();}
    }
    public SharedDriveFiles(string root,FolderIdentity? expected=null)
    {
        this.root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        ValidateLocalRoot(this.root);
        rootPins=PinDirectoryChain(this.root,out var identity);
        if(expected is not null&&expected!=identity)
        {
            foreach(var pin in rootPins)pin.Dispose();
            throw new UnauthorizedAccessException("原共享目录已被替换，未恢复虚拟机访问。");
        }
    }

    // Never adopt a pre-existing sibling, even if it is an empty directory or a link.
    internal static SharedFolder CreateTaskFolder(string workspace)
    {
        Paths.ValidateRoot(workspace);
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        using var parent=new SharedDriveFiles(full);
        if(!new DriveInfo(Path.GetPathRoot(full)!).DriveFormat.Equals("NTFS",StringComparison.OrdinalIgnoreCase))
            throw new SetupException("共享目录需要放在本机固定 NTFS 磁盘上的任务目录内。");
        for(int i=1;i<=20;i++)
        {
            string child=Path.Combine(full,i==1?FolderName:$"{FolderName} ({i})");
            if(!CreateDirectoryW(child,IntPtr.Zero))
            {
                int error=Marshal.GetLastWin32Error();
                if(error is 80 or 183)continue;
                throw new Win32Exception(error);
            }
            using var created=new SharedDriveFiles(child);
            if(Directory.EnumerateFileSystemEntries(child).Any())
                throw new SetupException("新建的共享目录不是空目录，未开放虚拟机访问。");
            return new(child,DirectoryIdentity(created.rootPins[^1]));
        }
        throw new SetupException("无法新建独立的共享目录：候选文件夹名称已被占用。");
    }

    private static FolderIdentity DirectoryIdentity(SafeFileHandle pin)
    {
        var info=Info(pin);
        if((info.Attributes&0x10)==0)throw new UnauthorizedAccessException("共享路径不是目录。");
        return new(info.Volume,(ulong)info.IndexHigh<<32|info.IndexLow,Time(info.Creation));
    }

    private static List<SafeFileHandle> PinDirectoryChain(string root,out FolderIdentity identity)
    {
        var paths=new Stack<string>();
        for(string? path=root;path is not null;path=Path.GetDirectoryName(path))paths.Push(path);
        var pins=new List<SafeFileHandle>();
        try
        {
            identity=default!;
            foreach(string path in paths)
            {
                // Pin every ancestor before opening the next component; do not follow junctions.
                var pin=CreateFileW(path,0x80,3,IntPtr.Zero,3,Backup|Reparse,IntPtr.Zero);
                if(pin.IsInvalid){int error=Marshal.GetLastWin32Error();pin.Dispose();throw new Win32Exception(error);}
                pins.Add(pin);identity=DirectoryIdentity(pin);
            }
            if(!Path.TrimEndingDirectorySeparator(FinalPath(pins[^1])).Equals(root,StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("共享目录必须使用实际本机路径，不能通过磁盘别名访问。");
            return pins;
        }
        catch{foreach(var pin in pins)pin.Dispose();throw;}
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var final=new System.Text.StringBuilder(32768);
        var size=GetFinalPathNameByHandleW(handle,final,32768,0);
        if(size==0)throw new Win32Exception(Marshal.GetLastWin32Error());
        if(size>=32768)throw new IOException("share_path_too_long");
        string path=final.ToString();
        return path.StartsWith(@"\\?\",StringComparison.Ordinal)?path[4..]:path;
    }

    internal static void ValidateLocalRoot(string root) {
        var full=Path.GetFullPath(root);
        if(full.StartsWith(@"\\")||new DriveInfo(Path.GetPathRoot(full)!).DriveType!=DriveType.Fixed)throw new IOException("share_local_disk_required");
        for(string? p=full;p is not null;p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException("share_root_link");
        // Reject known sync roots even when their contents have been hydrated locally.
        var sync=new List<string?>{Environment.GetEnvironmentVariable("OneDrive"),Environment.GetEnvironmentVariable("OneDriveCommercial"),Environment.GetEnvironmentVariable("OneDriveConsumer")};
        foreach(var hive in new[]{Microsoft.Win32.Registry.CurrentUser,Microsoft.Win32.Registry.LocalMachine}) {
            using var account=hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager");
            if(account is not null)foreach(var name in account.GetSubKeyNames())using(var entry=account.OpenSubKey(name+@"\UserSyncRoots"))
                if(entry is not null)foreach(var v in entry.GetValueNames())sync.Add(entry.GetValue(v) as string);
        }
        using(var accounts=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
            if(accounts is not null)foreach(var name in accounts.GetSubKeyNames())using(var entry=accounts.OpenSubKey(name))sync.Add(entry?.GetValue("UserFolder") as string);
        foreach(var s in sync.Where(s=>!string.IsNullOrWhiteSpace(s))) {
            var r=Path.GetFullPath(s!).TrimEnd('\\');
            if(full.Equals(r,StringComparison.OrdinalIgnoreCase)||full.StartsWith(r+"\\",StringComparison.OrdinalIgnoreCase))throw new UnauthorizedAccessException("share_cloud_root");
        }
    }
    private static void Check(bool ok){if(!ok)throw new Win32Exception(Marshal.GetLastWin32Error());}
    private static NativeInfo Info(SafeFileHandle h){Check(GetFileInformationByHandle(h,out var info));if((info.Attributes&0x400)!=0||info.Links>1)throw new UnauthorizedAccessException("share_link");return info;}
    internal static string[] Parts(string path) {
        if(path.Length>30000||path.Contains(':')||path.Contains('/')||path.Contains('\0')||path.StartsWith(@"\\"))throw new UnauthorizedAccessException("share_path");
        var parts=path.TrimStart('\\').Split('\\',StringSplitOptions.RemoveEmptyEntries);
        foreach(var part in parts)if(part is "." or ".."||part.EndsWith('.')||part.EndsWith(' ')||part.IndexOfAny(['*','?','"','<','>','|'])>=0||
            System.Text.RegularExpressions.Regex.IsMatch(part,@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase))throw new UnauthorizedAccessException("share_path");
        return parts;
    }
    private OpenFile Open(string name,uint access,bool directory,bool create,bool pin=false) {
        var parts=Parts(name);var parents=new List<SafeFileHandle>();SafeFileHandle? file=null;
        try {
            string current=root;
            for(int i=0;i<parts.Length;i++) {
                var parent=CreateFileW(current,0x80,3,IntPtr.Zero,3,Backup|Reparse,IntPtr.Zero);
                if(parent.IsInvalid){parent.Dispose();throw new Win32Exception(Marshal.GetLastWin32Error());}
                parents.Add(parent);Info(parent);current=Path.Combine(current,parts[i]);
            }
            // CreateDirectory is safe while parent names are pinned; verify the leaf without following it.
            if(create&&directory)Check(CreateDirectoryW(current,IntPtr.Zero));
            file=CreateFileW(current,access,pin?3u:!directory&&(access&0x116)!=0?1u:7u,IntPtr.Zero,create&&!directory?1u:3u,Backup|Reparse,IntPtr.Zero);
            if(file.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
            var info=Info(file);bool isDir=(info.Attributes&0x10)!=0;
            if(isDir!=directory)throw new Win32Exception(isDir?5:267);
            return new(file,parents,current,isDir,access);
        }catch{file?.Dispose();foreach(var h in parents)h.Dispose();throw;}
    }
    private static long Time(System.Runtime.InteropServices.ComTypes.FILETIME value)=>(long)((ulong)(uint)value.dwHighDateTime<<32|(uint)value.dwLowDateTime);
    private static ShareEntry Entry(OpenFile file,string name="") {
        var i=Info(file.Handle);
        ulong indexNumber=((ulong)i.IndexHigh<<32)|i.IndexLow;
        return new(name,i.Attributes,(long)((ulong)i.SizeHigh<<32|i.SizeLow),Time(i.Creation),Time(i.Access),Time(i.Write),indexNumber);
    }
    private OpenFile Get(long id)=>handles.TryGetValue(id,out var file)?file:throw new Win32Exception(6);
    public ShareReply Execute(ShareRequest r) {
        if(disposed)return new(6);
        try {
            if(DateTime.UtcNow>=nextRootCheck){ValidateLocalRoot(root);nextRootCheck=DateTime.UtcNow.AddSeconds(1);}
            if(r.Op=="ping")return new();
            if(r.Op=="volume"){var drive=new DriveInfo(Path.GetPathRoot(root)!);return new(Total:drive.TotalSize,Free:drive.AvailableFreeSpace,VolumeSerial:Info(rootPins[^1]).Volume);}
            if(r.Count<0||r.Count>SharedDriveProtocol.BlockSize||r.Offset<0||r.Data?.Length>SharedDriveProtocol.BlockSize)throw new Win32Exception(87);
            if(r.Op=="stat"){
                var name=Parts(r.Path);bool directory=r.Path=="\\"||r.Path=="";
                if(!directory){try{using var f=Open(r.Path,0x80,false,false);return new(Entry:Entry(f));}catch(Win32Exception ex)when(ex.NativeErrorCode==5){directory=true;}}
                using var d=Open(r.Path,0x80,directory,false);return new(Entry:Entry(d));
            }
            if(r.Op is "open" or "create") {
                if(handles.Count>=128)throw new Win32Exception(4);
                if((r.Access&~0x001F01FFu)!=0)throw new Win32Exception(5);
                var f=Open(r.Path,r.Access|0x80,(r.Options&1)!=0,r.Op=="create");
                handles.Add(++sequence,f);return new(Handle:sequence,Entry:Entry(f));
            }
            var file=Get(r.Handle);Info(file.Handle);
            string real=FinalPath(file.Handle);
            if(!real.Equals(root,StringComparison.OrdinalIgnoreCase)&&!real.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))throw new UnauthorizedAccessException("share_moved_outside");
            switch(r.Op) {
                case "close":handles.Remove(r.Handle);file.Dispose();return new();
                case "info":return new(Entry:Entry(file));
                case "read":{
                    byte[] data=new byte[r.Count];int count=RandomAccess.Read(file.Handle,data,r.Offset);return new(Data:data[..count],Count:count);
                }
                case "write":{
                    if(r.Data is null)throw new Win32Exception(87);
                    long offset=r.Flag?RandomAccess.GetLength(file.Handle):r.Offset;
                    RandomAccess.Write(file.Handle,r.Data,offset);return new(Count:r.Data.Length,Entry:Entry(file));
                }
                case "basic":{
                    if(file.Path.Equals(root,StringComparison.OrdinalIgnoreCase))throw new Win32Exception(5);
                    var m=r.Metadata??throw new Win32Exception(87);IntPtr b=Marshal.AllocHGlobal(40);
                    try{for(int i=0;i<40;i++)Marshal.WriteByte(b,i,0);Marshal.WriteInt64(b,0,m.Creation);Marshal.WriteInt64(b,8,m.Access);Marshal.WriteInt64(b,16,m.Write);
                        uint attrs=m.Attributes==uint.MaxValue?0:m.Attributes;
                        if((attrs&~0x20B7u)!=0)throw new Win32Exception(87);
                        Marshal.WriteInt32(b,32,(int)attrs);Check(SetFileInformationByHandle(file.Handle,0,b,40));
                    }finally{Marshal.FreeHGlobal(b);}return new(Entry:Entry(file));
                }
                case "size":RandomAccess.SetLength(file.Handle,r.Offset);return new(Entry:Entry(file));
                case "flush":if(!file.Directory)Check(FlushFileBuffers(file.Handle));return new(Entry:Entry(file));
                case "delete":{
                    if(file.Path.Equals(root,StringComparison.OrdinalIgnoreCase))throw new Win32Exception(5);
                    IntPtr b=Marshal.AllocHGlobal(4);try{Marshal.WriteInt32(b,1);Check(SetFileInformationByHandle(file.Handle,4,b,4));}finally{Marshal.FreeHGlobal(b);}return new();
                }
                case "can-delete":if(file.Directory&&Directory.EnumerateFileSystemEntries(file.Path).Any())throw new Win32Exception(145);return new();
                case "rename":{
                    var parts=Parts(r.Destination);if(parts.Length==0||file.Path.Equals(root,StringComparison.OrdinalIgnoreCase))throw new Win32Exception(5);
                    string destParent="\\"+string.Join('\\',parts[..^1]);using var parent=Open(destParent,0x80,true,false,pin:true);
                    string destination=Path.Combine(parent.Path,parts[^1]);
                    // Win32 FileRenameInfo requires RootDirectory=NULL; pin the destination parents while using the absolute name.
                    var name=System.Text.Encoding.Unicode.GetBytes(@"\\?\"+destination);int start=IntPtr.Size==8?20:12;int size=start+name.Length+sizeof(char);IntPtr b=Marshal.AllocHGlobal(size);
                    try{
                        for(int i=0;i<size;i++)Marshal.WriteByte(b,i,0);
                        Marshal.WriteInt32(b,r.Flag?1:0);Marshal.WriteIntPtr(b,IntPtr.Size==8?8:4,IntPtr.Zero);Marshal.WriteInt32(b,IntPtr.Size==8?16:8,name.Length);Marshal.Copy(name,0,b+start,name.Length);
                        Check(SetFileInformationByHandle(file.Handle,3,b,(uint)size));file.Path=destination;
                    }finally{Marshal.FreeHGlobal(b);}return new();
                }
                case "list":{
                    if(!file.Directory)throw new Win32Exception(267);
                    var rows=new List<ShareEntry>();
                    foreach(var path in Directory.EnumerateFileSystemEntries(file.Path).Order(StringComparer.OrdinalIgnoreCase)){
                        string name=Path.GetFileName(path);if(string.Compare(name,r.Path,StringComparison.OrdinalIgnoreCase)<=0)continue;
                        string rel="\\"+Path.GetRelativePath(root,path);
                        try{bool dir=(File.GetAttributes(path)&FileAttributes.Directory)!=0;using var child=Open(rel,0x80,dir,false);rows.Add(Entry(child,name));}catch(UnauthorizedAccessException){continue;}
                        if(rows.Count==256)break;
                    }
                    return new(Entries:rows.ToArray());
                }
                default:throw new Win32Exception(50);
            }
        }catch(UnauthorizedAccessException){return new(5);}catch(Win32Exception ex){return new(ex.NativeErrorCode);}catch(IOException ex){return new(ex.HResult&0xffff);}catch(ArgumentException){return new(87);}
    }
    public void Dispose(){disposed=true;foreach(var file in handles.Values)file.Dispose();handles.Clear();foreach(var pin in rootPins)pin.Dispose();}
}
