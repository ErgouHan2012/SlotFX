using SlotFX.Core;

namespace SlotFX.Game;

internal sealed partial class PenSession
{
    // Logical effect switches and the Penumbra resource table have different
    // cardinalities. Disabling the ambient effect must not hide its attachments.
    private static uint Physical(PenEntry e,uint logical)=>(logical&e.BoneMask)==0
        ?logical:(logical&~e.BoneMask)|(1u<<e.BoneOwner);

    private void ReleaseBones(PenEntry e){
        bytes-=e.BoneBytes;e.BoneBytes=0;
        e.BoneCancel?.Cancel();e.BoneCancel?.Dispose();e.BoneCancel=null;
        e.Bones=null;e.ReadingBones=null;e.Uploaded=false;
        e.BoneRevision=-1;e.RetryBones=0;e.BoneStatus="等待挂点资源";
    }

    private bool CheckBones(PenEntry e){
        var ticket=e.Lights[e.BoneOwner];
        if((e.Requested&e.BoneMask)==0||e.BoneRevision!=ticket.Revision)ReleaseBones(e);
        if((e.Requested&e.BoneMask)==0||!ticket.Ready||ticket.Source is not PenFile file||
            ticket.Textures is not {} paths||ticket.Resolved is not {} resolved)return false;
        e.BoneRevision=ticket.Revision;
        if(now<e.RetryBones)return false;
        try{
            if(e.Bones==null&&e.ReadingBones==null){
                // Include the worker's reservation in the same scene-wide limit as
                // model textures. Do not re-read the file for each of the five joints.
                const long reserve=112L*1024*1024;
                if(!settings.UnlimitedEffects&&bytes+reserve>DecodeBudget){
                    e.BoneStatus="骨骼光效超出同屏资源预算";e.RetryBones=now+1;
                    return false;
                }
                var files=new Dictionary<string,PenFile>(StringComparer.Ordinal);
                for(int i=0;i<paths.Length;i++)if(resolved[i] is {} src)files.Add(paths[i],src);
                var project=e.Mesh!.Work;
                int period=project.Spec.LoopFrames;
                int[] ids=project.Layers.Where(x=>x.Info.Attached).Select(x=>x.Info.AttachmentId).ToArray();
                e.BoneCancel=CancellationTokenSource.CreateLinkedTokenSource(e.Cancel.Token);
                var token=e.BoneCancel.Token;
                e.BoneBytes=reserve;bytes+=reserve;
                e.BoneStatus="正在读取原骨骼光效";
                e.ReadingBones=read.Begin(()=>Avfx.ReadBones(file.Read(),period,ids,path=>{
                    token.ThrowIfCancellationRequested();
                    if(!files.TryGetValue(path,out var texture))throw new InvalidDataException("缺少骨骼光效贴图");
                    return texture.Read();
                }),token);
            }
            if(e.ReadingBones is {} task){
                if(!task.IsCompleted)return false;
                var result=task.GetAwaiter().GetResult();
                if(result.Bytes>e.BoneBytes)throw new InvalidDataException("挂点光效超过解码预算");
                bytes+=result.Bytes-e.BoneBytes;e.BoneBytes=result.Bytes;
                e.Bones=result;e.ReadingBones=null;
                e.BoneCancel?.Dispose();e.BoneCancel=null;
                e.Uploaded=!RequireUpload;
                e.BoneStatus="等待模型和挂点贴图上传";
            }
            if(!e.Uploaded)return false;
            e.BoneStatus="原骨骼光效就绪";
            return true;
        }catch(Exception ex){
            ReleaseBones(e);e.BoneRevision=ticket.Revision;
            e.BoneStatus=SafeError(ex);e.RetryBones=now+6;
            return false;
        }
    }
}
