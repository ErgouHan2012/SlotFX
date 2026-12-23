using J = System.Text.Json.JsonElement;
namespace SlotFX.Core;

internal sealed partial class Glb
{
    private Rig Load(bool motionLibrary)
    {
        if(motionLibrary)
            foreach(var name in new[]{"images","textures","materials","meshes","skins"})
                Must(List(root,name,0).Length==0,"动作库仅接受局部骨骼动画");
        var images=List(root,"images",64).Select(ReadImage).ToArray();
        var tex=List(root,"textures",128).Select(t=>{
            var index=Int(t,"source",-1); Pick(images,index); return index; }).ToArray();
        var mats=List(root,"materials",256).Select(m=>ReadSurface(m,tex)).ToArray();
        var all=new List<Geometry>();
        int[][] meshes=List(root,"meshes",256).Select(m=>List(m,"primitives",128).Select(p=>{
            Must(all.Count<256,"网格批次超过 256");
            all.Add(ReadGeometry(p,mats)); return all.Count-1; }).ToArray()).ToArray();
        J[] nodes=List(root,"nodes",4096);
        Must(nodes.Length!=0,"GLB 没有节点");
        int[] parents=Enumerable.Repeat(-1,nodes.Length).ToArray();
        var children=new int[nodes.Length][];
        for(int i=0;i<nodes.Length;i++){
            children[i]=List(nodes[i],"children",nodes.Length).Select(j=>j.GetInt32()).ToArray();
            foreach(int child in children[i]){
                Must((uint)child<nodes.Length && child!=i && parents[child]==-1,"节点父子关系无效或重复");
                parents[child]=i;
            }
        }
        var topo=new List<int>(nodes.Length);
        for(int i=0;i<nodes.Length;i++) if(parents[i]<0)topo.Add(i);
        for(int i=0;i<topo.Count;i++)topo.AddRange(children[topo[i]]);
        Must(topo.Count==nodes.Length,"GLB 骨骼层级有循环");
        var visible=new bool[nodes.Length];
        J[] scenes=List(root,"scenes",64);
        if(scenes.Length==0)Array.Fill(visible,true);
        else foreach(var sn in List(Pick(scenes,Int(root,"scene")),"nodes",nodes.Length)){
            int i=sn.GetInt32(); Must(Pick(parents,i)==-1,"场景根节点存在父级"); visible[i]=true;
        }
        foreach(int i in topo)if(parents[i]>=0)visible[i]=visible[parents[i]];
        var skins=List(root,"skins",64).Select(s=>{
            var joints=List(s,"joints",Rig.MaxJoints).Select(o=>o.GetInt32()).ToArray();
            Must(joints.Length>0 && joints.Distinct().Count()==joints.Length && joints.All(j=>(uint)j<nodes.Length),"骨架含无效或重复关节");
            var ibm=Enumerable.Repeat(Matrix4x4.Identity,joints.Length).ToArray();
            if(s.TryGetProperty("inverseBindMatrices",out var inverse)){
                var a=new Access(this,inverse.GetInt32(),"MAT4",joints.Length);
                for(int i=0;i<ibm.Length;i++){ibm[i]=a.Matrix(i);Must(FxMath.Safe(ibm[i]),"反绑定矩阵无效");}
            }
            return new Skin(joints,ibm);
        }).ToArray();
        Must(skins.Sum(s=>s.Joints.Length)<=8192,"骨架总数超出预算");
        var bones=new Node[nodes.Length];var parts=new List<DrawPart>();
        for(int i=0;i<nodes.Length;i++){
            var n=nodes[i];
            Matrix4x4? matrix=null;
            if(n.TryGetProperty("matrix",out var mat)){
                Must(!Has(n,"translation")&&!Has(n,"scale")&&!Has(n,"rotation") && mat.GetArrayLength()==16,"GLB 矩阵与 TRS 不能并用");
                var values=mat.EnumerateArray().Select(x=>Finite(x.GetSingle())).ToArray();
                matrix=MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(values.AsSpan()));
            }
            bones[i]=new Node(Text(n,"name",$"node{i}"),parents[i],XYZ(V(n,"scale",Vector4.One,3)),
                Unit(V(n,"rotation",Vector4.UnitW,4)),XYZ(V(n,"translation",default,3)),matrix);
            if(!visible[i]||!Has(n,"mesh")) continue;
            int skin=Int(n,"skin",-1);
            Must(skin>=-1 && skin<skins.Length,"骨架索引越界");
            foreach(int g in Pick(meshes,Int(n,"mesh"))){
                var geo=all[g];
                Must(skin<0 || geo.HasWeights && geo.MaxJoint<skins[skin].Joints.Length,"顶点骨骼与绑定表不匹配");
                Must(parts.Count<256,"可见批次超过 256");
                parts.Add(new DrawPart(i,skin,g));
            }
        }
        Must(motionLibrary?parts.Count==0:parts.Count>0 && parts.Sum(p=>(long)all[p.Geometry].Triangles.Length)<=900000,"没有可见网格或三角面超过 30 万");
        var clips=List(root,"animations",64).Select((a,i)=>ReadClip(a,i,bones)).ToArray();
        Must(clips.Select(c=>c.Name).Distinct(StringComparer.Ordinal).Count()==clips.Length,"动画不能重名");
        return new Rig(bones,topo.ToArray(),skins,all.ToArray(),parts.ToArray(),clips,images);
    }

    private Clip ReadClip(J item,int index,Node[] nodes)
    {
        var samplers=List(item,"samplers",12288);
        var occupied=new HashSet<(int,Property)>();
        var curves=new List<Curve>();
        float duration=0;
        foreach(var channel in List(item,"channels",12288)){
            var sampler=Pick(samplers,Int(channel,"sampler",-1));
            var target=channel.GetProperty("target");
            int node=Int(target,"node",-1);
            Must(Pick(nodes,node).StaticMatrix==null,"动画节点需要 TRS 变换");
            var prop=Text(target,"path") switch {
                "translation"=>Property.Translate, "rotation"=>Property.Rotate, "scale"=>Property.Scale,
                _=>throw new InvalidDataException("仅支持位移、旋转、缩放骨骼曲线")};
            Must(occupied.Add((node,prop)),"重复动画通道");
            var mode=Text(sampler,"interpolation","LINEAR") switch {
                "LINEAR"=>Blend.Linear,"STEP"=>Blend.Step,"CUBICSPLINE"=>Blend.Cubic,
                _=>throw new InvalidDataException("不支持的插值方式")};
            int stride=mode==Blend.Cubic?3:1;
            var times=new Access(this,Int(sampler,"input",-1),"SCALAR");
            var values=new Access(this,Int(sampler,"output",-1),prop==Property.Rotate?"VEC4":"VEC3",times.Count*stride);
            Must(times.Type==5126 && values.Type==5126 && (keyBudget-=values.Count)>=0,"动画必须使用浮点通道且不超过 200 万个采样值");
            var ts=new float[times.Count];var vs=new Vector4[values.Count];
            for(int k=0;k<ts.Length;k++){
                ts[k]=times.F(k);
                Must(ts[k] is >=0 and <=3600 && (k==0||ts[k]>ts[k-1]),"动画时间应严格递增且介于 0 至 3600 秒");
            }
            for(int k=0;k<vs.Length;k++){
                vs[k]=values.Vec4(k);
                if(prop==Property.Rotate && (stride==1 || k%3==1)){
                    var q=Unit(vs[k]); vs[k]=new Vector4(q.X,q.Y,q.Z,q.W);
                }
            }
            duration=Math.Max(duration,ts[^1]);
            curves.Add(new Curve(node,prop,mode,ts,vs));
        }
        Must(curves.Count!=0,"空动画");
        return new Clip(Text(item,"name",$"clip{index}"),duration,curves.ToArray());
    }
}
