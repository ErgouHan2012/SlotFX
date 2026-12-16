using SlotFX.Core;

namespace SlotFX.Game;

// Collection paths and engine handles are independent observations. Texture counts cover
// custom paths from the parsed, requested layers only. Shared texture names count once.
internal readonly record struct PenLightReport(int Layers,int Requested,int Files,int Parsed,
    int Maps,int Present,int Ready,int Playing,int Failed,int Suppressed,bool Online,bool Supported,int Points=0,int Baked=0,int ActivePoints=0,bool Holding=false,bool SoloFallback=false,int Direct=0,int FileCount=0)
{
    internal string Describe(){
        if(Layers==0)return "作品无附加光效";
        if(Requested==0)return "未请求附加光效 · 请检查本人、配对和分层开关";
        var subset=Requested==Layers?"":$"已选 {Requested}/{Layers} · ";
        int count=FileCount==0?Requested:FileCount;
        var maps=Parsed==0?"光效贴图待解析":$"{(Parsed==count?"":"已解析层")}光效贴图 {Present}/{Maps}";
        var reasons=new List<string>();
        if(!Supported)reasons.Add("内置播放需要 0.2.2 或更新的作品");
        else if(!Online)reasons.Add("播放端未连接");
        if(Ready<Requested)reasons.Add("等待或核对资源");
        if(Suppressed>0)reasons.Add($"预算限制 {Suppressed} 层");
        if(Failed>0)reasons.Add($"启动或定位失败 {Failed} 层，请查插件日志");
        if(Holding)reasons.Add("等待同起");
        else if(SoloFallback)reasons.Add("暂时只显示模型");
        else if(Online&&Supported&&Playing+Failed+Suppressed<Ready)reasons.Add("等待循环触发或实例名额");
        string why=reasons.Count==0?"":" · "+string.Join(" · ",reasons);
        var motion=Direct!=0?$" · 原骨骼直挂 {ActivePoints}/{Direct}":Points==0?"":$" · 挂点实例 {ActivePoints}/{Points}（AVFX 轨迹 {Baked}，实时定位 {Points-Baked}）";
        return $"{subset}AVFX 文件 {Files}/{count} · {maps} · 资源齐全 {Ready}/{Requested} · 已建实例 {Playing}/{Requested}"+motion+why;
    }
}

internal sealed partial class PenSession
{
    internal PenLightReport Inspect(PenEntry e,Playback playback){
        int files=0,parsed=0,playing=0,failed=0,suppressed=0;
        var tickets=new HashSet<PenLight>();
        var maps=new HashSet<string>(StringComparer.Ordinal);
        var absent=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<e.Lights.Length;i++){
            if((e.Requested&(1u<<i))==0)continue;
            var ticket=e.Lights[i];
            if(!tickets.Add(ticket))continue;
            if(ticket.Source.HasValue)files++;
            if(ticket.Textures is not {} paths||ticket.Present is not {} present)continue;
            parsed++;
            for(int n=0;n<paths.Length;n++){
                if(!paths[n].StartsWith(PenFormat.Short,StringComparison.Ordinal))continue;
                maps.Add(paths[n]);
                if(!present[n])absent.Add(paths[n]);
            }
        }
        int points=0,baked=0,active=0;
        Instance? instance=null;
        if(e.Mesh is {} mesh){
            playback.Running.TryGetValue(new(e.Actor,e.Slot,mesh.Work.Spec.Id),out instance);
            for(int i=0;i<mesh.Work.Layers.Length;i++){
                var layer=mesh.Work.Layers[i].Info;
                if((e.Requested&(1u<<i))==0||layer.Follow!=Follow.Point)continue;
                points++;
                if(layer.NativeMotion)baked++;
                if(instance?.Active(i)==true)active++;
            }
        }
        if(instance!=null){
            playing=instance.LayerCount;failed=instance.FailedLayers;
            if(instance.Choice.ShowFx)suppressed=BitOperations.PopCount(e.Ready&e.Requested&instance.Choice.MuteMask);
        }
        return new(e.Lights.Length,BitOperations.PopCount(e.Requested),files,parsed,maps.Count,maps.Count-absent.Count,
            BitOperations.PopCount(e.Ready&e.Requested),playing,failed,suppressed,PlayerOnline,!builtin||e.Header?.NativeInputs==true,points,baked,active,e.Holding,e.SoloFallback,
            BitOperations.PopCount(e.BoneMask&e.Requested),tickets.Count);
    }
}
