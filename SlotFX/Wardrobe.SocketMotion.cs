using SlotFX.Core;

namespace SlotFX.Wardrobe;

// A PHYB is optional and belongs to the same source as its exact SKLB.
// The asset loader runs on the outfit worker. The player reads no files.
internal sealed partial class SocketMotion
{
    internal sealed record Source(LocalFiles Files,string Path,SocketFallback.Tree Tree,
        Dictionary<string,string> Parents,Func<string,byte[]?>? Archive);
    private readonly record struct Link(int Index,Vector3 Position,Vector3 Axis,float Angle,float Scale);
    private sealed record Chain(string Anchor,Link[] Links,Vector3 End,Vector3 Gravity,float Damping,float Speed);
    private const int MaxChains=8,MaxLinks=32,MaxPerChain=16;
    private readonly Chain[] chains;
    private SocketMotion(Chain[] chains)=>this.chains=chains;
    internal int Count=>chains.Length;
    internal int Bones=>chains.Sum(c=>c.Links.Length);
    internal Player Create()=>new(this);
    internal static string Resource(string path)=>path.Replace("/skl_","/phy_",StringComparison.Ordinal)[..^5]+".phyb";

    internal static SocketMotion? Prepare(Rig rig,string?[] targets,List<Source> sources,CancellationToken token){
        if(rig.Skins.Length!=1||rig.Nodes.Length!=targets.Length||rig.Skins[0].Joints.Length!=targets.Length)return null;
        var model=new Dictionary<string,int>(StringComparer.Ordinal);
        for(int i=0;i<targets.Length;i++){
            if(rig.Skins[0].Joints[i]!=i||!model.TryAdd(rig.Nodes[i].Name,i))return null;
        }
        var selected=new Dictionary<string,Source?>(StringComparer.Ordinal);
        foreach(var s in sources)
            foreach(var (name,parent) in s.Parents)
                if(model.TryGetValue(name,out int j)&&targets[j]==parent&&!selected.TryAdd(name,s))selected[name]=null;
        List<Chain> result=[];
        int cost=0;
        foreach(var s in sources){
            token.ThrowIfCancellationRequested();
            if(!selected.ContainsValue(s)||s.Tree.Rest==null)continue;
            string path=Resource(s.Path);
            // A modded skeleton cannot inherit an unrelated original PHYB or
            // one from another link with the same tNNNN resource path.
            bool supplied=s.Files.HasSocketAsset(s.Path);
            if(supplied!=s.Files.HasSocketAsset(path)||!supplied&&s.Archive==null)continue;
            try{
                var bytes=s.Files.Read(path,1<<20,supplied?null:s.Archive);
                if(bytes==null)continue;
                foreach(var chain in Read(bytes,s,model,selected)){
                    if(result.Count>=MaxChains||cost+chain.Links.Length>MaxLinks)continue;
                    result.Add(chain);cost+=chain.Links.Length;
                }
            }catch(Exception e)when(e is not OperationCanceledException and not OutOfMemoryException){
                // A malformed selected auxiliary file leaves this source rigid.
            }
        }
        return result.Count==0?null:new(result.ToArray());
    }

    // Type 2 with no collision container. A group with named collisions,
    // connectors, animation attraction, springs, pins or plane constraints
    // is never approximated by a free chain. Unknown variants remain rigid.
    private static List<Chain> Read(byte[] b,Source s,Dictionary<string,int> model,Dictionary<string,Source?> selected){
        int I(int at)=>BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
        int U(int at)=>BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));
        float F(int at)=>BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(at));
        Vector3 V(int at)=>new(F(at),F(at+4),F(at+8));
        if(b.Length<92||I(0)!=0x01000001||I(4)!=2||I(8)!=16||I(12)!=16)return [];
        int groups=I(16);
        const int start=20;
        if(groups is <1 or >32||start+72*groups>b.Length)return [];
        var used=new List<(int From,int To)>();
        int Block(int offset,int size){
            if(offset<72*groups||(offset&3)!=0||offset>b.Length-start-size)return -1;
            int a=start+offset;
            foreach(var (from,to) in used)if(a<to&&a+size>from)return -1;
            used.Add((a,a+size));return a;
        }
        var candidates=new List<(int Group,int Row,int Nodes,string[] Names)>();
        var references=new HashSet<string>(StringComparer.Ordinal);
        var duplicates=new HashSet<string>(StringComparer.Ordinal);
        int chainCount=0;
        for(int k=0;k<groups;k++){
            int g=start+k*72;
            int count=b[g+2];
            if(count==0)continue;
            if((chainCount+=count)>64)return [];
            int rows=Block(I(g+48),count*48);
            if(rows<0)return [];
            bool free=U(g)==0&&b[g+3]==0&&I(g+4)==0&&V(g+20)==Vector3.Zero&&U(g+32)==2&&U(g+34)==1&&b[g+36]==19;
            for(int i=0;i<count;i++){
                int c=rows+48*i,n=U(c+2);
                if(n is <1 or >64)return [];
                int first=Block(I(c+44),n*84);
                if(first<0)return [];
                bool admit=free&&n>=2&&n<=MaxPerChain+1&&U(c)==0&&I(c+36)==0;
                string[] names=new string[n-1];
                for(int j=0;j<n;j++){
                    int p=first+84*j;
                    var name=b.AsSpan(p,32);
                    int width=name.IndexOf((byte)0);
                    if(width<0||name[..width].IndexOfAnyExceptInRange((byte)32,(byte)126)>=0)return [];
                    if(width>0){
                        var value=Encoding.ASCII.GetString(b,p,width);
                        if(!references.Add(value))duplicates.Add(value);
                        if(j<n-1)names[j]=value;
                    }
                    if((width==0)!=(j==n-1)||F(p+32) is not (>=0 and <=2)||F(p+36)!=0||
                        !float.IsFinite(F(p+40))||F(p+44) is not (>=0 and <=10)||F(p+48) is not (>0 and <=MathF.PI)||
                        V(p+64)!=Vector3.Zero||I(p+76)!=0||I(p+80)!=0)admit=false;
                }
                if(admit)candidates.Add((g,c,first,names));
            }
        }
        var tree=s.Tree;var rest=tree.Rest!;
        var indices=tree.Names.Select((name,i)=>(name,i)).ToDictionary(x=>x.name,x=>x.i,StringComparer.Ordinal);
        var children=new int[tree.Names.Length];
        foreach(int parent in tree.Parents)if(parent>=0)children[parent]++;
        List<Chain> result=[];
        foreach(var (g,c,h,names) in candidates){
            Vector3 gravity=V(g+8);
            float damp=F(c+4),speed=F(c+8);
            if(!(gravity.LengthSquared()<=10000)||!(damp>=0&&damp<=1&&speed>0&&speed<=100))continue;
            var links=new Link[names.Length];
            string? anchor=null;
            int last=-1;
            Vector3 end=default;
            for(int j=0;j<names.Length;j++){
                string name=names[j];int at=h+84*j;
                if(duplicates.Contains(name)||!ReferenceEquals(selected.GetValueOrDefault(name),s)||
                    !indices.TryGetValue(name,out int bone)||bone<tree.Pins.Length)break;
                int p=tree.Parents[bone];
                if(p<0||j>0&&p!=last||j==0&&references.Contains(tree.Names[p]))break;
                if(j==0)anchor=s.Parents[name];
                if(s.Parents[name]!=anchor||children[bone]!=(j+1<names.Length?1:0))break;
                Vector3 offset=rest[bone].Translation;
                if(j+1<names.Length){
                    if(!indices.TryGetValue(names[j+1],out int next))break;
                    end=rest[next].Translation;
                }else end=Vector3.Transform(V(c+24),rest[bone]);
                Vector3 ray=end-offset,axis=Vector3.TransformNormal(V(at+52),rest[p]);
                float cone=F(at+48);
                if(!(ray.Length() is >.002f and <2)||!(axis.LengthSquared() is >1e-8f and <10000))break;
                axis=Vector3.Normalize(axis);
                if(Vector3.Dot(axis,Vector3.Normalize(ray))<MathF.Cos(cone)-.00001f)break;
                links[j]=new(model[name],offset,axis,cone,F(at+44));
                last=bone;
                if(j+1==names.Length)result.Add(new(anchor!,links,end,gravity,damp,speed));
            }
        }
        return result;
    }
}
