namespace SlotFX.Wardrobe;

// Model-origin simple animation. All positions below are original VEmt
// points indexed by VNum. Only zero-speed, undamped ballistic drops are
// accepted here. A cone, an unknown direction or a random volume must not
// silently turn into a point or a guessed path.
internal sealed record GearPowder(Vector3[] Origins,Vector3 Gravity,int Count,int Interval,int Spread,int Life,
    Vector2 Small,Vector2 Large,float Exponent,Vector2 ScaleRange,float Rotation,int Columns,int Rows,int CellInterval,
    bool Reverse,int[] Frames,Vector4[] Colors)
{
    internal Vector4 At(float elapsed){
        for(int i=1;i<4;i++)
            if(elapsed<Frames[i])return Vector4.Lerp(Colors[i-1],Colors[i],(elapsed-Frames[i-1])/(Frames[i]-Frames[i-1]));
        return Colors[3];
    }
    internal Vector4 Atlas(float elapsed,int width,int height){
        int cells=Columns*Rows;
        int index=(int)(elapsed/CellInterval);
        if(Reverse&&cells>1){
            int span=(cells-1)*2;
            index%=span;if(index>=cells)index=span-index;
        }else index%=cells;
        // A quad has centred UVs. Sample only within its own atlas tile.
        return new(1f/Columns-1f/width,1f/Rows-1f/height,(index%Columns+.5f)/Columns-.5f,(index/Columns+.5f)/Rows-.5f);
    }

    // Independent random samples stay within the authored bounds. The
    // calendar is built once, bounded, and indexed directly after a stall.
    // The game's exact random sequence is unavailable to this renderer.
    internal sealed class Runtime
    {
        private struct Released
        {
            internal bool Set;
            internal long Birth;
            internal double Sample;
            internal Vector3 World;
            internal float Size;
        }
        private const int Period=256;
        private readonly GearPowder p;
        private readonly uint seed;
        private readonly int[] times=new int[Period];
        private readonly Released[] slots;
        private readonly int length;
        private double prior=-1,earliest;
        private Vector3 pivot;
        internal Runtime(GearPowder program,int id){
            p=program;slots=new Released[p.Count];
            int clock=0;
            uint rnd=seed=unchecked(((uint)id+1u)*0x7feb352du)|1;
            for(int i=0;i<Period;i++){
                times[i]=clock;
                clock+=p.Interval+(int)(Next(ref rnd)*(p.Spread*2+1))-p.Spread;
                // bCrN is required by the reader. Never displace a star
                // before the end of its authored life when the pool fills.
                if(i+1>=p.Count)clock=Math.Max(clock,times[i+1-p.Count]+p.Life);
            }
            for(int i=1;i<p.Count;i++)clock=Math.Max(clock,times[Period+i-p.Count]+p.Life-times[i]);
            length=clock;
        }
        internal void Reset(){
            prior=-1;earliest=0;
            Array.Clear(slots);
        }
        private static float Next(ref uint state){
            state^=state<<13;state^=state>>17;state^=state<<5;
            return (state>>8)*(1f/16777216);
        }
        internal void Draw(GearCue cue,double age,Matrix4x4 parent,Vector4 tint,int width,int height,List<Core.FxDraw> output,bool live,float sizeFactor=1){
            // A new real actor has no previous socket samples. A static
            // offline preview can directly sample any phase with its fixed rig.
            if(prior<0||age<prior||age-prior>9||Vector3.DistanceSquared(pivot,parent.Translation)>4){
                Reset();if(live)earliest=Math.Floor(age);
            }
            prior=age;pivot=parent.Translation;
            var cycle=(long)(age/length);
            var local=(int)Math.Floor(age-cycle*length);
            int index=Array.BinarySearch(times,local);
            if(index<0)index=~index-1;
            var layer=cue.Layer;
            var target=layer.Motion.Matrix(age,default,default,default)*parent;
            if(!Core.FxMath.Safe(target)){Reset();return;}
            var color=layer.Paint.At(age)*tint;
            for(int n=0;n<p.Count&&output.Count<GearVfx.MaxDraws;n++){
                if(index<0){if(cycle==0)break;cycle--;index=Period-1;}
                long number=cycle*Period+index;
                long birth=cycle*length+times[index--];
                double elapsed=age-birth;
                if(birth<earliest||elapsed>=p.Life)break;
                if(elapsed<0)continue;
                float t=(float)elapsed;
                ref var slot=ref slots[number%p.Count];
                // A late pose may replace the current birth's socket. Once
                // released, an older star never moves with the next pose.
                if(!slot.Set||slot.Birth!=birth||slot.Sample==age){
                    slot.Set=true;slot.Sample=age;slot.Birth=birth;slot.Size=sizeFactor;
                    slot.World=Vector3.Transform(p.Origins[number%p.Origins.Length],target);
                }
                var point=slot.World+p.Gravity*(.5f*t*t);
                uint random=unchecked(seed+(uint)number*0x9e3779b9u)|1;
                var size=Vector2.Lerp(p.Large,p.Small,MathF.Pow(t/p.Life,p.Exponent))*
                    (p.ScaleRange.X+Next(ref random)*(p.ScaleRange.Y-p.ScaleRange.X));
                var world=Matrix4x4.CreateScale(size.X*slot.Size,size.Y*slot.Size,1)*Matrix4x4.CreateRotationZ(p.Rotation);
                world.Translation=point;
                Vector4 c=Vector4.Min(color*p.At(t),new(256,256,256,1));
                if(c.W<.000001f||!float.IsFinite(c.LengthSquared())||!Core.FxMath.Safe(world))continue;
                output.Add(new(layer.Particle,false,layer.Geometry,world,c,true,true,layer.Material,
                    p.Atlas(t,width,height),default,default,default,0));
            }
        }
    }
}
