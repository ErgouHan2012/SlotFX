using SlotFX.Wardrobe;

namespace SlotFX.Wardrobe
{
    internal sealed record GearSequence(GearMotion Root,int Emitter,int Interval,bool HalfTurn);
}

namespace SlotFX.Core
{
    internal static partial class Avfx
    {
        private sealed partial class FootReader
        {
            // A root point may emit one other point on a fixed interval.
            // Resolve the child once and forbid its own children. There
            // is no recursive graph traversal or unbounded expansion.
            private GearSequence GearChild(Tag[] emitters,GearStart start,ref Tag[] root,ref int end){
                Need(end==int.MaxValue&&N(root,"RBDT")==2&&!root.Any(t=>t.Name is "CrCR" or "CrIR"),"子发射器外层");
                var row=GearTarget(One(root,"ItEm"));
                int target=N(row,"TgtB");
                Need(GearFlag(row,"bEnb")&&(uint)target<emitters.Length&&target!=start.Emitter&&
                    N(row,"CrTm")==0&&N(row,"CrCn")==0&&N(row,"CrPr")==100&&
                    N(row,"PICd")==2&&N(row,"PICo")==0&&N(row,"PrLk")==-1&&GearInheritsTransform(row),
                    "子发射器引用或跟随方式");
                Zero(row,"LoDr","ICSK","IPbV","IPbL","StFr","OvrR","bGD","BIAX","BIAZ","GenD","bStN","bOvr");
                float angle=GearFloat(row,"BIAY");
                Need(angle==0||MathF.Abs(angle)==MathF.PI,"子发射器注入角");
                Unit(root,"CrC");var step=GearValues(root,"CrI",null,16384);
                float ticks=step.Value(0);Need(step.Fixed&&ticks>=1&&ticks==(int)ticks,"子发射器间隔");
                var motion=GearTransform(root,"ROT",false);
                root=GearPointEmitter(emitters[target]);
                end=Life(root,true);
                Need(N(root,"RBDT")==2&&N(root,"EmCn")==0&&end is >=1 and <=600,"子发射器嵌套或寿命");
                return new(motion,target,(int)ticks,angle!=0);
            }
            private bool GearInheritsTransform(Tag[] row)=>
                GearFlag(row,"ICbP")&&GearFlag(row,"ICbR")&&GearFlag(row,"ICbS")&&!GearFlag(row,"ICbB");
            private Tag[] GearTarget(Tag entry)=>
                GearRow(entry,"bEnb","bEnb","TgtB","LoDr","CrTm","CrCn","CrPr","PICd","PICo","ICbS","ICbR","ICbP",
                    "ICbB","ICSK","IPbV","IPbL","bOvr","OvrV","OvrR","PrLk","StFr","bStN","BIAX","BIAY","BIAZ","GenD","bGD");
        }
    }
}
