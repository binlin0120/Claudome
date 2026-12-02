using System.IO;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace Claudome.Transport;

public sealed record SharedDriveGrant(string VmId,string WorkspaceId,string ServiceId,string Key,string Generation);
public sealed record ShareEntry(string Name,uint Attributes,long Size,long Creation,long Access,long Write,ulong IndexNumber=0);
public sealed record ShareRequest(string Op,long Handle=0,string Path="",string Destination="",long Offset=0,int Count=0,byte[]? Data=null,uint Access=0,uint Options=0,bool Flag=false,ShareEntry? Metadata=null);
public sealed record ShareReply(int Error=0,long Handle=0,ShareEntry? Entry=null,ShareEntry[]? Entries=null,byte[]? Data=null,int Count=0,long Total=0,long Free=0,uint VolumeSerial=0);
public static class SharedDriveProtocol
{
    public const int BlockSize=64*1024,MaximumFrame=2*1024*1024;
    public static Guid ServiceId(Guid vm) => new(SHA256.HashData(Encoding.UTF8.GetBytes("ClaudomeSharedDriveV1:"+vm.ToString("D")))[..16]);
    private static byte[] Proof(SharedDriveGrant grant,string role,byte[] a,byte[] b) {
        var context=Encoding.UTF8.GetBytes("CLDFIL01:"+role+":"+grant.VmId+":"+grant.WorkspaceId+":"+grant.ServiceId+":"+grant.Generation);
        var key=Convert.FromBase64String(grant.Key);
        try { byte[] input=[..context,..a,..b]; return HMACSHA256.HashData(key,input); } finally { CryptographicOperations.ZeroMemory(key); }
    }
    public static async Task Authenticate(Stream stream,SharedDriveGrant grant,bool server,CancellationToken token) {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(5));var ct=timeout.Token;
        var mine=RandomNumberGenerator.GetBytes(32);
        if(server) {
            await stream.WriteAsync("CLDFIL01"u8.ToArray(),ct);await stream.WriteAsync(mine,ct);
            var reply=new byte[64];await stream.ReadExactlyAsync(reply,ct);var theirs=reply[..32];
            if(!CryptographicOperations.FixedTimeEquals(reply.AsSpan(32),Proof(grant,"guest",mine,theirs))) throw new UnauthorizedAccessException("share_auth");
            await stream.WriteAsync(Proof(grant,"host",mine,theirs),ct);
        } else {
            var hello=new byte[40];await stream.ReadExactlyAsync(hello,ct);
            if(!hello.AsSpan(0,8).SequenceEqual("CLDFIL01"u8)) throw new IOException("share_version");
            var theirs=hello[8..];await stream.WriteAsync(mine,ct);await stream.WriteAsync(Proof(grant,"guest",theirs,mine),ct);
            var proof=new byte[32];await stream.ReadExactlyAsync(proof,ct);
            if(!CryptographicOperations.FixedTimeEquals(proof,Proof(grant,"host",theirs,mine))) throw new UnauthorizedAccessException("share_auth");
        }
    }
    public static async Task Write<T>(Stream stream,T value,CancellationToken ct) {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(value);
        if(bytes.Length>MaximumFrame)throw new IOException("share_frame_limit");
        byte[] length=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(length,bytes.Length);
        await stream.WriteAsync(length,ct);await stream.WriteAsync(bytes,ct);
    }
    public static async Task<T> Read<T>(Stream stream,CancellationToken ct) {
        byte[] length=new byte[4];await stream.ReadExactlyAsync(length,ct);int count=BinaryPrimitives.ReadInt32LittleEndian(length);
        if(count<2||count>MaximumFrame)throw new IOException("share_frame_limit");
        byte[] bytes=new byte[count];await stream.ReadExactlyAsync(bytes,ct);
        return JsonSerializer.Deserialize<T>(bytes)??throw new IOException("share_frame_invalid");
    }
}
