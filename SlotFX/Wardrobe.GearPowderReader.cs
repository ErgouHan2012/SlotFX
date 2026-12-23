using SlotFX.Wardrobe;

namespace SlotFX.Core;

internal static partial class Avfx
{
    private sealed partial class FootReader
    {
        // Powder means PrVT 1. It has no relation to the TD / DPow
        // distortion curve. Compile only the model-origin subset of Smpl.
        private GearPowder ReadGearPowder(Tag[] source){
            var data=Sub(source,"Data");
            Allow(data,"bMV","bLoc","bLgt","LgtT","CnOf");
            Need(!GearFlag(data,"bMV",true)&&!GearFlag(data,"bLoc",true)&&!GearFlag(data,"bLgt")&&
                (uint)N(data,"LgtT")<=2&&GearFloat(data,"CnOf")==.5f,"星屑附加变换");
            var s=Sub(source,"Smpl");
            Allow(s,"SIPT","SIDT","SBDT","CCnt","CrAX","CrAY","CrAZ","CAX","CAY","CAZ",
                "CGX","CGY","CGZ","SBX","SBY","SEX","SEY","SC","SRX0","SRX1","SRY0","SRY1",
                "RIX","RIY","RIZ","RAX","RAY","RAZ","RBX","RBY","RBZ","RVX","RVY","RVZ","VMin","VMax",
                "FltR","FltS","UvCU","UvCV","UvIv","UvNR","UvLC","IJMN","VBMN","IRD0","IRD1","PvtX","PvtY",
                "BlkN","LLin","LLax","CrI","CrIR","CrIC","CrIL","CrLR","bCrN","bRUV","bSRL","bBnP","bSnP","PolT","Cols","Frms");
            Need(s.DistinctBy(t=>t.Name).Count()==s.Length,"星屑参数重复");
            Need(N(s,"SIPT")==1&&N(s,"SIDT")==0&&N(s,"SBDT")==0&&N(s,"VBMN")==-1&&
                N(s,"BlkN")==1&&N(s,"PolT")==1&&N(s,"CrIC")==1&&GearFlag(s,"bCrN")&&!GearFlag(s,"bBnP")&&
                !GearFlag(s,"bSnP")&&GearFlag(s,"bSRL"),"星屑发射或跟随方式");
            if(s.Any(t=>t.Name=="CrLR"))Zero(s,"CrLR");
            Zero(s,"CrAX","CrAY","CrAZ","VMin","VMax","RIX","RIY","RIZ","RAX","RAY","RAZ",
                "RBX","RBY","RVX","RVY","RVZ","PvtX","PvtY","UvNR","UvLC");
            float F(string key)=>GearFloat(s,key);
            Need(F("CAX")==1&&F("CAY")==1&&F("CAZ")==1&&F("SRY0")==1&&F("SRY1")==1&&
                F("FltR")==1&&F("FltS") is >=0 and <=1,"星屑阻尼");
            int capacity=N(s,"CCnt"),life=N(s,"CrIL"),interval=N(s,"CrI"),spread=N(s,"CrIR");
            Need(capacity is >=1 and <=GearVfx.MaxDraws&&life is >=1 and <=600&&interval is >=1 and <=600&&
                 spread>=0&&spread<interval,"星屑时长或数量");
            int columns=N(s,"UvCU"),rows=N(s,"UvCV"),cellTicks=N(s,"UvIv");
            Need(columns is >=1 and <=16&&rows is >=1 and <=16&&cellTicks is >=1 and <=600,"星屑图集");
            var small=new Vector2(F("SEX"),F("SEY"));var large=new Vector2(F("SBX"),F("SBY"));
            var range=new Vector2(F("SRX0"),F("SRX1"));
            var gravity=new Vector3(F("CGX"),F("CGY"),F("CGZ"));
            float exponent=F("SC"),angle=F("RBZ");
            static bool Size(Vector2 v)=>v.X is >0 and <=4&&v.Y is >0 and <=4;
            Need(Size(small)&&Size(large)&&Size(range)&&gravity.Length()*(.5f*life*life)<=16&&
                 exponent is >0 and <=32&&MathF.Abs(angle)<=MathF.Tau+.0001f,"星屑范围");
            var cols=One(s,"Cols");var keys=One(s,"Frms");
            Need(cols.Size==16&&keys.Size==8,"星屑颜色序列");
            var frames=new int[4];var colors=new Vector4[4];
            for(int i=0;i<4;i++){
                int at=cols.At+i*4;
                int t=U16(keys.At+i*2);
                Need(i==0?t==0:t>frames[i-1]&&t<=life,"星屑颜色帧");
                frames[i]=t;
                colors[i]=new Vector4(raw[at],raw[at+1],raw[at+2],raw[at+3])/255f;
            }
            int id=N(s,"IJMN");
            Need((uint)id<meshes.Length,"星屑顶点模型引用");
            var model=Rows(meshes[id]);
            Allow(model,"VNum","VEmt","VDrw","VIdx");
            var origins=GearOrigins(model,capacity);
            return new(origins,gravity,capacity,interval,spread,life,small,large,exponent,range,angle,
                columns,rows,cellTicks,GearFlag(s,"bRUV"),frames,colors);
        }
        // A light model can own both a drawable mesh and emitter vertices.
        // Validate the latter but never pass their colours to the mesh.
        private int GearLightMesh(int index){
            int key=-2-index; // -1 is the billboard quad. Non-negative IDs are strict draw-only meshes.
            if(models.TryGetValue(key,out var existing))return existing;
            Need((uint)index<meshes.Length,"发光模型编号");
            var model=Rows(meshes[index]);
            Allow(model,"VNum","VEmt","VDrw","VIdx");
            if(model.Any(t=>t.Name is "VNum" or "VEmt"))GearOrigins(model,0);
            return DrawMesh(key,model);
        }
        private Vector3[] GearOrigins(Tag[] model,int capacity){
            var vertices=One(model,"VEmt");var order=One(model,"VNum");
            int count=vertices.Size/28;
            Need(count is >=1 and <=512&&vertices.Size==count*28&&order.Size==count*2,"星屑顶点数量");
            Need((bytes+=count*16L+capacity*64L+2048)<=GearVfx.MaxBytes,"星屑数据超限");
            var origins=new Vector3[count];var seen=new bool[count];
            for(int i=0;i<count;i++){
                int n=U16(order.At+2*i);
                Need((uint)n<count&&!seen[n],"星屑顶点顺序");
                seen[n]=true;
                int at=vertices.At+n*28;
                var point=new Vector3(Float(at),Float(at+4),Float(at+8));
                var normal=new Vector3(Float(at+12),Float(at+16),Float(at+20));
                Need(point.LengthSquared()<=256&&normal.LengthSquared()<=4&&
                     (capacity==0||BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at+24))==uint.MaxValue),"星屑模型数据");
                origins[i]=point;
            }
            return origins;
        }
        private static void CheckPowderUv(GearPowder p,GearUvTrack[] tracks,FxMaterial material,RawPixels image){
            var v=tracks[0];
            Need(material.Second==-1&&material.Third==-1&&material.Distort==-1&&
                v.U.Fixed&&v.U.Value(0)==1&&v.V.Fixed&&v.V.Value(0)==1&&
                v.RU==GearCurve.Zero&&v.RV==GearCurve.Zero&&v.X==GearCurve.Zero&&v.Y==GearCurve.Zero&&
                v.RX==GearCurve.Zero&&v.RY==GearCurve.Zero&&v.Angle==GearCurve.Zero&&v.Mirror==0&&
                image.Width>=2*p.Columns&&image.Height>=2*p.Rows&&image.Width%p.Columns==0&&image.Height%p.Rows==0,"星屑图集布局");
        }
    }
}
