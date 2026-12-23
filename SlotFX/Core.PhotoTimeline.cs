namespace SlotFX.Core;

// Local and transient. A GPose clock only maps the samples of an admitted
// instance. The host clock still owns eligibility, mounts, callbacks and AVFX.
internal sealed class PhotoTimeline
{
    internal sealed class Track(object key,string name,int rate,int length)
    {
        internal object Key {get;private set;}=key;
        internal readonly string Name=name;
        internal readonly int Rate=rate;
        private readonly int baseLength=length;
        internal int Length {get;private set;}=length;
        internal int Seen;
        internal double Absolute{get;private set;}
        private double? segment,origin;
        internal double Position=>segment??(Length>0?Absolute%Length:Absolute);
        internal void Display(EmoteTrack clip,double frame){
            Length=clip.End+(clip.Loop?0:1);
            segment=frame;
        }
        internal int Frame=>Math.Min(Last,(int)Math.Floor(Position+1e-7));
        // Equipment emitters have no fixed authored loop length. Expand in
        // 30-second steps so that advancing from a page boundary still works.
        internal int Last=>Length>0?Length-1:Math.Max(1800,((int)(Absolute/900.0)+1)*900);
        internal double Seconds=>Position/Rate;
        private double offset;
        private bool initialized,rebase,seek;
        internal bool Edited{get;private set;}

        // A library refresh can replace a live rack instance after a complete
        // re-decode. Keep only the edited clock within this same GPose owner.
        internal bool Rebind(Instance current,int fps,int length){
            if(!Edited||Rate!=fps||baseLength!=length||current.Rack.Id==Guid.Empty||
                Key is not Instance old||current.Rack!=old.Rack||
                current.Choice.Project.Fingerprint!=old.Choice.Project.Fingerprint||
                current.Choice.Project.Spec.Id!=old.Choice.Project.Spec.Id)return false;
            if(old.Emotes!=null)current.Emotes?.CopyFrom(old.Emotes);
            Key=current;
            Resume();
            return true;
        }

        internal void Seek(int frame){
            frame=Math.Clamp(frame,0,Last);
            if(segment!=null){
                origin??=Absolute-Position;
                Absolute=Math.Max(0,origin.Value+frame);
                segment=frame;
            }else Absolute=frame;
            initialized=true;seek=Edited=true;
        }
        internal void Resume()=>rebase=Edited=true;
        internal double Sample(double real,bool held,out bool jumped){
            jumped=seek;seek=false;
            if(!initialized){Absolute=Math.Max(0,real);initialized=true;}
            if(held){Edited=true;return Absolute;}
            origin=null;
            if(rebase){offset=Absolute-real;rebase=false;}
            // Preserve preroll on an untouched clock, including negative samples.
            double value=real+offset;
            Absolute=Math.Max(0,value);
            return value;
        }
    }

    private readonly List<Track> items=new(8);
    private ActorId owner;
    private int serial;
    private Track? selected;
    internal bool Active{get;private set;}
    internal bool Held{get;private set;}
    internal bool Native{get;private set;}
    internal IReadOnlyList<Track> Items=>items;
    internal Track? Selected=>selected;
    internal bool Owns(ActorId actor)=>Active&&owner==actor;

    internal void Reset(){
        owner=default;Active=Held=Native=false;
        items.Clear();selected=null;
    }
    internal void Begin(ActorId actor){
        if(!actor.IsPose||actor.PoseSource.Story||actor.PoseSource.Index!=0){Reset();return;}
        if(!Owns(actor)){Reset();owner=actor;Active=true;}
        serial++;Native=false;
    }
    internal void End(){
        if(!Active)return;
        for(int i=items.Count-1;i>=0;i--){
            if(items[i].Seen==serial)continue;
            if(selected==items[i])selected=null;
            items.RemoveAt(i);
        }
        if(selected==null&&items.Count!=0)selected=items[0];
    }
    internal void Select(Track track){if(items.Contains(track))selected=track;}
    internal bool Hold(bool value){
        if(!Active||Held==value)return false;
        Held=value;
        if(!value)foreach(var item in items)item.Resume();
        return true;
    }
    internal bool Seek(int frame){
        if(!Active||selected==null)return false;
        Hold(true);
        selected.Seek(frame);
        return true;
    }
    internal bool SeekSeconds(double seconds){
        if(!double.IsFinite(seconds)||seconds<0||selected==null)return false;
        return Seek((int)Math.Round(Math.Min(seconds*selected.Rate,selected.Last),MidpointRounding.AwayFromZero));
    }
    internal bool Step(int direction){
        if(selected==null||direction==0)return false;
        int next=selected.Frame+Math.Sign(direction);
        if(selected.Length>0){
            if(next<0)next=selected.Last;
            if(next>selected.Last)next=0;
        }
        return Seek(next);
    }
    internal void MarkNative()=>Native=true;
    internal Track? ForMotion(Instance instance){
        foreach(var item in items)if(item.Seen==serial&&ReferenceEquals(item.Key,instance))return item;
        return null;
    }
    internal double Map(object key,string name,int fps,int length,double real,out bool jumped){
        return Map(key,name,fps,length,real,out jumped,out _);
    }
    internal double Map(object key,string name,int fps,int length,double real,out bool jumped,out bool edited){
        jumped=edited=false;
        if(!Active||fps<1||!double.IsFinite(real))return real;
        Track? found=null;
        foreach(var item in items)if(ReferenceEquals(item.Key,key)){found=item;break;}
        if(found==null&&key is Instance instance&&instance.Rack.Id!=Guid.Empty)
            foreach(var item in items)if(item.Seen!=serial&&item.Rebind(instance,fps,length)){found=item;break;}
        if(found==null){
            found=new Track(key,name,fps,length);
            items.Add(found);
            if(selected==null||selected.Length==0&&length>0)selected=found;
        }
        found.Seen=serial;
        double value=found.Sample(real,Held,out jumped);
        edited=found.Edited;
        return value;
    }
}
