using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Game;
using Human=FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using VisibilityFlags=FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;

namespace SlotFX.Wardrobe;

// The framework tick resolves the outfit and owns IPC. A later UI preparation
// event can see a newer character transform and pose. Resample immediately
// before recording the D3D commands on that same thread. Never predict motion,
// and never touch the character from the render queue callback.
internal sealed class LatePose
{
    private readonly BodyPose body=new(),main=new(),off=new();
    private readonly record struct Target(int Index,Pose Pose,Garment? Piece,bool Light=false,Instance? Work=null,int Count=1);
    private readonly List<Target> targets=new(Outfit.MaxPieces);
    private ActorId owner;
    private List<MeshFrame>? destination;
    private int thread;
    private bool consumed,character;
    private bool readColor;
    private Vector3? color;
    private float muscleTone=1;
    private Vector3? hairColor,highlightColor;
    private Matrix4x4 previousRoot;
    private bool? bodyReady,mainReady,offReady;
    private BodyPose.HandSample mainSample,offSample;
    private SnapshotIdentity identity;
    private readonly uint[] appearance=new uint[SlotRules.Wearables];
    private long observed;
    private nint table;
    private int race;
    private bool parentCleared,detachedOnly;

    internal int Missing {get;private set;}
    internal int Drawn {get;private set;}
    internal int Skinned {get;private set;}
    internal int Lights {get;private set;}
    internal bool LightUnavailable {get;private set;}
    internal bool PreviewEmpty;
    internal bool MoveChains;
    internal int Captured {get;private set;}
    internal int Moved {get;private set;}
    internal int Dropped {get;private set;}
    internal void Clear(){
        Reset();
        body.Clear();main.Clear();off.Clear();
        owner=default;Missing=0;
    }
    internal void Reset(){
        Drawn=Skinned=Lights=0;LightUnavailable=false;
        targets.Clear();destination=null;previousRoot=default;
        consumed=readColor=false;color=null;muscleTone=1;bodyReady=mainReady=offReady=null;
        hairColor=highlightColor=null;
        observed=0;identity=default;mainSample=offSample=default;parentCleared=detachedOnly=false;
    }
    internal void Begin(ActorId actor,List<MeshFrame> output,bool isCharacter){
        Reset();
        if(owner!=actor)Missing=0;
        owner=actor;destination=output;character=isCharacter;
        thread=Environment.CurrentManagedThreadId;
        if(Scene.CanReadScene&&Drawing(actor,false))observed=Stopwatch.GetTimestamp();
    }
    private BodyPose? Sample(Slot slot){
        if(slot==Slot.MainHand)
            return (mainReady??=character&&main.Capture(owner,slot,true,ref mainSample,consumed,parentCleared))?main:null;
        if(slot==Slot.OffHand)
            return (offReady??=character&&off.Capture(owner,slot,true,ref offSample,consumed,parentCleared))?off:null;
        return (bodyReady??=body.Capture(owner,null,true))?body:null;
    }
    private bool CaptureGarment(Garment piece,double seconds,out MeshFrame frame){
        frame=default;
        if(Sample(piece.Slot) is {} host)return piece.Frame(host,out frame,color,MoveChains&&!owner.IsPose?seconds:null);
        piece.ResetMotion();
        return PreviewEmpty&&character&&piece.Slot.IsWeapon()&&piece.Model.Grip is {} grip&&
            Sample(Slot.Body) is {} anchor&&grip.Frame(owner,anchor,out frame,color,parentCleared);
    }
    internal bool Collect(Garment piece,double seconds=0){
        if(piece.Model.LightOnly||destination==null||observed==0||consumed){piece.ResetMotion();return false;}
        if(!readColor){readColor=true;color=LatePoseSkin.Read(owner,out muscleTone,out hairColor,out highlightColor);}
        if(!CaptureGarment(piece,seconds,out var frame))return false;
        targets.Add(new(destination.Count,frame.Pose,piece));
        destination.Add(frame with{Seconds=seconds,MuscleTone=muscleTone,HairColor=hairColor,HighlightColor=highlightColor});
        Drawn|=frame.Clothing;
        if(piece.HasSkin)Skinned|=frame.Clothing;
        return true;
    }
    internal bool CollectLight(Garment piece,double seconds,PhotoTimeline? photo=null){
        if(destination==null||observed==0||consumed||piece.Light==null)return false;
        // Never borrow the body root for a weapon-specific EID. An empty
        // hand can still preview a static mesh without a compatible socket.
        if(Sample(piece.Slot) is not {} host){LightUnavailable=true;return false;}
        double phase=piece.Phase(seconds);
        if(photo!=null&&photo.Owns(owner))phase=photo.Map(piece,piece.Slot.ToString(),30,0,phase*30,out _)/30;
        if(!piece.Light.Frame(host,phase,out var frame)){
            LightUnavailable=true;return false;
        }
        targets.Add(new(destination.Count,frame.Pose,piece,true));
        destination.Add(frame);
        Lights++;
        return true;
    }
    // The local library bypasses the trigger, never the authored hold bone.
    // A missing hand must not send a prop to the character's feet.
    internal bool Anchor(Project work,in Matrix4x4 root,out Matrix4x4 anchor){
        anchor=root;
        if(!SocketSpace.Prop(work))return true;
        return observed!=0&&!detachedOnly&&thread==Environment.CurrentManagedThreadId&&
            Sample(Slot.Body) is {} host&&host.TryBoneWorld(work.Spec.Stand!.Bone,out anchor)&&
            anchor!=default&&Vector3.DistanceSquared(anchor.Translation,root.Translation)<100;
    }
    internal void CollectEffects(List<MeshFrame> output,int start,Matrix4x4 root,Instance? work=null){
        if(!ReferenceEquals(output,destination)||(uint)start>=(uint)output.Count)return;
        previousRoot=root;
        if(start<output.Count&&work!=null&&SocketSpace.HasSockets(work.Choice.Project)){
            targets.Add(new(start,output[start].Pose,null,Work:work,Count:output.Count-start));
            return;
        }
        for(int i=start;i<output.Count;i++)targets.Add(new(i,output[i].Pose,null));
    }

    private static bool Present(IObjectTable objects,ushort index,ulong id,nint address,out IGameObject? current){
        current=null;
        if(address==0||index>=objects.Length||objects.GetObjectAddress(index)!=address)return false;
        var obj=objects[index];
        if(obj==null||obj.Address!=address||obj.ObjectIndex!=index||obj.GameObjectId!=id||!obj.IsValid())return false;
        current=obj;
        return true;
    }
    // IsVisible may be cleared between the update and render phases. Accept
    // that transition only for this one update's exact visible actor. Never
    // reuse it for a replacement, an explicit hide or a delayed callback.
    private unsafe bool Drawing(ActorId actor,bool late){
        if(actor.Address==0||actor.Draw==0||actor.Skeleton==0)return false;
        var game=(GameObject*)actor.Address;
        var draw=game->DrawObject;
        if((nint)draw!=actor.Draw||(game->RenderFlags&VisibilityFlags.Model)!=0)return false;
        if(!late&&!draw->IsVisible||late&&table!=(nint)draw->VirtualTable)return false;
        var human=(Human*)draw;
        if((nint)human->Skeleton!=actor.Skeleton)return false;
        if(!SnapshotIdentity.TryRead(actor.Skeleton,out var now)){
            // A temporarily missing animation buffer on the same live rig
            // cannot anchor meshes, but released world particles still exist.
            if(!late||!identity.SameContainer(actor.Skeleton))return false;
            detachedOnly=true;
        }
        var gear=human->EquipmentModels;
        if(gear.Length<appearance.Length)return false;
        if(!late){
            identity=now;table=(nint)draw->VirtualTable;race=BodyPose.ReadRace(actor);
            for(int i=0;i<appearance.Length;i++)appearance[i]=gear[i].Id|((uint)gear[i].Variant<<16);
            return true;
        }
        if(!detachedOnly&&identity!=now||BodyPose.Available&&(race==0||race!=BodyPose.ReadRace(actor)))return false;
        if(!draw->IsVisible){
            if(table==0||Stopwatch.GetElapsedTime(observed).TotalSeconds>=.25)return false;
            for(int i=0;i<appearance.Length;i++)
                if(appearance[i]!=(gear[i].Id|((uint)gear[i].Variant<<16)))return false;
            parentCleared=true;
        }
        return true;
    }
    private bool Live(IObjectTable objects,out IGameObject? subject){
        subject=null;
        if(observed==0||!Scene.CanReadScene||!Present(objects,owner.Index,owner.GameId,owner.Address,out subject))return false;
        character&=subject is ICharacter;
        if(owner.IsPose){
            var source=owner.PoseSource;
            if(!Present(objects,source.Index,source.GameId,source.Address,out _)||!SameSource(source))return false;
        }
        return Drawing(owner,true);
    }
    // Ordinary equipped projects share the same draw/rig lifetime checks as
    // garments, including the owner of a GPose copy. No wardrobe is required.
    internal bool Watch(ActorId actor,IObjectTable objects,List<MeshFrame> output,out Vector3 position){
        position=default;
        if(!Scene.CanReadScene||!Present(objects,actor.Index,actor.GameId,actor.Address,out var obj))return false;
        position=obj!.Position;
        Begin(actor,output,obj is ICharacter);
        return observed!=0&&float.IsFinite(position.LengthSquared());
    }
    internal bool Resample(IObjectTable objects,out Matrix4x4 root,out Vector3 position,out bool human){
        root=default;position=default;human=false;
        if(consumed||thread!=Environment.CurrentManagedThreadId||!Live(objects,out var obj)||detachedOnly)return false;
        consumed=true;human=character;position=obj!.Position;
        return Scene.ReadRoot(owner.Skeleton,out root)==Scene.Status.Ready&&
            Vector3.DistanceSquared(position,root.Translation)<=2500;
    }
    private static unsafe bool SameSource(PoseSource source)=>(nint)((GameObject*)source.Address)->DrawObject==source.Draw;
    private static bool MoveEffect(List<MeshFrame> frames,int index,in Matrix4x4 relative){
        if(relative==Matrix4x4.Identity)return true;
        var frame=frames[index];
        if(frame.Particles==null){
            if(relative==default)return false;
            var world=frame.World*relative;
            if(!FxMath.Safe(world))return false;
            frames[index]=frame with{World=world};
            return true;
        }
        // BoneEffect rebuilds this list every Tick. A missing anchor cancels
        // only held particles, never those already released into world space.
        var particles=frame.Particles as List<FxDraw>??frame.Particles.ToList();
        int kept=0;
        for(int i=0;i<particles.Count;i++){
            var p=particles[i];
            if(p.Follow){
                if(relative==default)continue;
                var world=p.World*relative;
                if(!FxMath.Safe(world))continue;
                p=p with{World=world};
            }
            if(kept!=i||p.Follow)particles[kept]=p;
            kept++;
        }
        if(kept<particles.Count)particles.RemoveRange(kept,particles.Count-kept);
        if(!ReferenceEquals(particles,frame.Particles))frames[index]=frame with{Particles=particles};
        return kept!=0;
    }

    internal bool Refresh(ActorId actor,IObjectTable objects,List<MeshFrame> output){
        if(consumed||targets.Count==0||!ReferenceEquals(destination,output)||
            thread!=Environment.CurrentManagedThreadId)return true;
        consumed=true;
        bool live;
        try{live=actor==owner&&Live(objects,out _);}
        catch(Exception){live=false;} // The object table can go away during logout.
        bodyReady=mainReady=offReady=null;
        bool missing=false,changed=false,rebased=false;
        Matrix4x4 correction=default;
        int lost=0,visible=0,skin=0;
        // Only our frames can be replaced or removed. Other actors, retained
        // ground marks and active effects may have appended their own frames.
        for(int i=targets.Count-1;i>=0;i--){
            var target=targets[i];int at=target.Index;
            if((uint)at>=(uint)output.Count||!ReferenceEquals(output[at].Pose,target.Pose)){
                if(target.Light){Lights--;LightUnavailable=true;}
                else if(target.Piece!=null){target.Piece.ResetMotion();lost|=1<<(int)target.Piece.Slot;missing=true;}
                continue;
            }
            if(target.Work is {} work){
                int count=target.Count;
                if(count>output.Count-at){missing=true;continue;}
                // Rebuild each socket from its original palette, including
                // billboards. Never rotate the previous frame a second time.
                if(live&&!detachedOnly&&work.Sample.Key==owner&&work.Sample.Self&&work.Sample.Authorized&&
                    (bodyReady==true?body.TryBoneWorld("n_root",out var baseRoot):
                        Scene.ReadRoot(owner.Skeleton,out baseRoot)==Scene.Status.Ready)&&
                    Anchor(work.Choice.Project,baseRoot,out var next)&&work.Reanchor(output,at,count,next)){
                    changed|=work.Sample.Root!=next;
                    continue;
                }
                for(int j=at+count-1;j>=at;j--)if(!live||!MoveEffect(output,j,default))output.RemoveAt(j);
                missing=true;continue;
            }
            if(target.Light){
                var item=target.Piece!;
                if(live&&!detachedOnly&&Sample(item.Slot) is {} host&&item.Light!.Frame(host,output[at].Seconds,out var light)&&
                    ReferenceEquals(light.Pose,target.Pose)){
                    output[at]=light;continue;
                }
                // An unresolved effect never authorizes or invalidates the
                // draw receipt for a separate piece in the same body slot.
                output.RemoveAt(at);Lights--;LightUnavailable=true;continue;
            }
            if(target.Piece is {} piece){
                int bit=1<<(int)piece.Slot;
                if(live&&!detachedOnly&&CaptureGarment(piece,output[at].Seconds,out var fresh)&&ReferenceEquals(fresh.Pose,target.Pose)){
                    visible|=fresh.Clothing;
                    if(piece.HasSkin)skin|=fresh.Clothing;
                    changed|=output[at].World!=fresh.World;
                    output[at]=fresh with{Seconds=output[at].Seconds,MuscleTone=muscleTone,HairColor=hairColor,HighlightColor=highlightColor};
                    continue;
                }
                piece.ResetMotion();lost|=bit;
            }else if(live){
                if(!rebased){
                    rebased=true;
                    Matrix4x4 root;
                    if(!detachedOnly&&(bodyReady==true?body.TryBoneWorld("n_root",out root):Scene.ReadRoot(owner.Skeleton,out root)==Scene.Status.Ready)){
                        if(root==previousRoot)correction=Matrix4x4.Identity;
                        else if(Matrix4x4.Invert(previousRoot,out var inverse)&&FxMath.Safe(inverse*root)){
                            correction=inverse*root;
                            changed=true;
                        }
                    }
                    if(correction==default)missing=true;
                }
                if(MoveEffect(output,at,correction))continue;
            }
            output.RemoveAt(at);missing=true;
        }
        Drawn=visible;Skinned=skin;Missing=lost&~visible;
        Captured++;
        if(changed)Moved++;
        if(missing)Dropped++;
        return !missing;
    }
}
