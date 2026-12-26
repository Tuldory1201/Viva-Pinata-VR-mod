// 0.6.28 native moving-center proof. Same scoped renderer as static proof, new native quaternion calculation.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
namespace VivaPinataVR {
  public static partial class CameraProbe {
    // A one-bit transient was observed only while the host was waiting for
    // an already-armed native stereo pair. Never accept that bit as a stock
    // camera, never arm a new request during the hold and never bypass the
    // native entry/return checks. Require the exact request and sound counters.
    sealed class LiveScopedOverrideSurvey {
      public const int Limit=12,DeadlineMs=24;
      public int Holds,Resumes;
      public double MaxMs;
    }
    static bool ScopedOverrideRequestSound(RenderRepeatHook.Status r,PairLatchHook.MatrixStatus m,int pair,uint expected){
      if(r==null||m==null||pair<1||expected==0||r.Enabled!=1||r.Error!=0||m.Error!=0
        ||r.ExpectedLeft!=expected||r.State<1||r.State>3||r.Active>1||m.Active>1||m.Pending>1||m.Permit>1)return false;
      uint prior=2u*(uint)(pair-1),end=2u*(uint)pair;
      if(r.ExtraCalls<(uint)(pair-1)||r.ExtraCalls>(uint)pair||m.Shifts<prior||m.Shifts>end
        ||m.Restores<prior||m.Restores>m.Shifts||m.Shifts-m.Restores>1)return false;
      if(r.State==3&&(r.ExtraCalls!=(uint)pair||m.Shifts!=end||m.Restores!=end||m.Active!=0||m.Pending!=0||m.Permit!=0))return false;
      return true;
    }
    static RenderRepeatHook.Status DynamicRepeatProof(Process g,IntPtr h,long b,long camera,RenderRepeatHook repeat,LiveNativePollTiming poll=null,int pair=0,PairLatchHook latch=null,uint expected=0,LiveScopedOverrideSurvey survey=null,StreamWriter log=null){
      Stopwatch clock=Stopwatch.StartNew(),hold=null;RenderRepeatHook.Status s=null;
      while(clock.Elapsed.TotalSeconds<2){
        if(hold!=null&&hold.Elapsed.TotalMilliseconds>=LiveScopedOverrideSurvey.DeadlineMs)
          throw new TimeoutException("Scoped override did not return to stock in 24ms; no more pair requests.");
        try{BenchGuard(g,h,b,camera,"native_repeat_wait",pair);}
        catch(GardenTransitionException e){
          string last=s==null?"not_sampled":s.Describe();
          if(survey==null||latch==null||log==null||!e.OverrideOnly||(hold==null&&survey.Holds>=LiveScopedOverrideSurvey.Limit))
            throw new GardenTransitionException(e.Message+" | last_repeat_status="+last);
          // Read the command that is already in flight; this is not a new arm.
          RenderRepeatHook.Status current=repeat.Info();PairLatchHook.MatrixStatus m=latch.MatrixInfo();
          if(!ScopedOverrideRequestSound(current,m,pair,expected))
            throw new GardenTransitionException(e.Message+" | native request proof refused; last_repeat_status="+last+" current_repeat_status="+(current==null?"unreadable":current.Describe()));
          if(hold==null){
            hold=Stopwatch.StartNew();survey.Holds++;
            Note(log,"SCOPED OVERRIDE WAIT pair="+pair+" | "+e.Message+" | current="+current.Describe()
              +" scope_active="+m.Active+" permit="+m.Permit+" shifts="+m.Shifts+" restores="+m.Restores+" | read only");
          }
          // If the wrapper is no longer active, do not wait in a changed scene.
          // Require an immediate strict reread; the normal loop still checks
          // it again before recognizing completion.
          if(current.Active==0){
            BenchGuard(g,h,b,camera,"native_override_stock_recheck",pair);
            continue;
          }
          if(hold.Elapsed.TotalMilliseconds>=LiveScopedOverrideSurvey.DeadlineMs)
            throw new TimeoutException("Scoped override wait deadline; no more pair requests.");
          // Native assembly independently insists on override==0 at both eye
          // entry and return. A native refusal remains fatal in normal proof.
          if(poll!=null)poll.SleepOne();else Thread.Sleep(1);
          continue;
        }
        if(hold!=null){
          double elapsed=hold.Elapsed.TotalMilliseconds;
          if(elapsed>=LiveScopedOverrideSurvey.DeadlineMs)
            throw new TimeoutException("Scoped override returned after deadline; no more pair requests.");
          survey.Resumes++;survey.MaxMs=Math.Max(survey.MaxMs,elapsed);
          Note(log,"SCOPED OVERRIDE RESUME pair="+pair+" wait_ms="+N(elapsed)+" | strict stock guard returned; full native proof still required");
          hold=null;
        }
        s=repeat.Info();if(poll!=null)poll.Checks++;if(s==null)throw new IOException("Repeat status unavailable.");if(s.State==4||(s.State==3&&s.Active==0))return s;if(poll!=null)poll.SleepOne();else Thread.Sleep(1);
      }
      throw new TimeoutException("Dynamic repeat did not quiesce: "+(s==null?"null":s.Describe()));
    }
    public static void RunPlacementDynamicProof(){RunPlacementDynamic(null);}
    public static void RunGardenDynamicProof(){RunPlacementDynamic(null,true);}
    public static void RunGardenHeadPositionProof(){RunPlacementDynamic(null,true,true);}
    public static void RunGardenHeadRotationProof(){RunPlacementDynamic(null,true,true,true);}
    // The full-cycle caller owns stop and has already verified the merchant cleanup.
    static void RunPlacementDynamic(PlacementCycleStage stage,bool garden=false,bool headPosition=false,bool headRotation=false,bool firstPerson=false,bool optics=false,bool livePreview=false,bool fastLive=false,bool precisePoll=false,bool preciseStockReturn=false,bool preciseConsumer=false,bool slowYaw=false,bool walk=false,bool extendedWalk=false,bool recoverWalk=false,bool retryWaitWalk=false){
      if((walk&&!slowYaw)||(extendedWalk&&!walk)||(recoverWalk&&!extendedWalk)||(retryWaitWalk&&!recoverWalk))throw new ArgumentException("Walk requires verified yaw profile.");
      GardenWalkController walking=null;
      if(stage==null)stop=false;Process game=null;IntPtr h=IntPtr.Zero;long b=0;BackbufferHook ordinary=null,capture=null;ViewHook view=null;EyeProjectionHook projection=null;PairLatchHook latch=null;RenderRepeatHook repeat=null;
      Sample anchor=null;V firstPersonCenter=new V();EyeBitmap original=null;StreamWriter log=null;string folder=null;GardenHeadPosition head=null;double[][] opticalCoeffs=null;int opticalVerified=0;bool opticalReturnSafe=true;LiveFirstPersonStream live=null;bool liveJoined=true;LiveProducerTiming perf=null;LivePrecisePollTimer pollTimer=null;
      bool cleanup=true,removedOrdinary=false,attemptedOrdinaryRemoval=false,scopeSafe=true,complete=false,saved=true;
      const double poseMailboxWaitLimitMs=150;
      Stopwatch poseMailboxWait=null;int poseMailboxHolds=0,poseMailboxResumes=0;double maxPoseMailboxWaitMs=0;
      int stockReadRetries=0,stockReadRecovered=0,stockRead2D=0,stockRead2DRecovered=0;
      LiveScopedOverrideSurvey scopedOverride=slowYaw?new LiveScopedOverrideSurvey():null;
      int verified=0,positive=0,empty=0;uint rawCalls=0,shifts=0,restores=0;long records=0;
      var samples=new List<SeriesSample>();SeriesSample pending=null;SeriesSample[] last=new SeriesSample[2];Stopwatch active=new Stopwatch();V moveOrigin=new V(),previousCenter=new V();int moving=0,motionPairs=0,nextSample=2,movingReplayLR=0,movingReplayRL=0;double maxMove=0,maxStep=0,totalMove=0;ConsoleCancelEventHandler handler=delegate(object sender,ConsoleCancelEventArgs e){e.Cancel=true;stop=true;};Console.CancelKeyPress+=handler;
      try{
        string tag=DateTime.Now.ToString("yyyyMMdd_HHmmss_fff",Inv);folder="VPVR_DYNAMIC_SAMPLES_"+tag;Directory.CreateDirectory(folder);
        log=slowYaw?(StreamWriter)new LiveTraceWriter("VPVR_DYNAMIC_"+tag+".txt"):new StreamWriter("VPVR_DYNAMIC_"+tag+".txt");log.AutoFlush=!slowYaw;
        if(fastLive)perf=new LiveProducerTiming(tag);
        Note(log,retryWaitWalk?"VPVR 0.6.76 WALK COMPOSITOR RETRY | 60S | bounded 45ms reacquisition after a rejected pair without additional blocking wait; same strict native and final Submit guards.":recoverWalk?"VPVR 0.6.75 WALK SHORT-PAUSE RECOVERY | 60S | same 0.6m/s and 3m radius, no collision/terrain query | distinguish short transport pauses from hard rearm.":extendedWalk?"VPVR 0.6.74 EXTENDED LEFT STICK 60S | 0.6 m/s, up to 3m radius, unchanged native scope and transport | seated | no collisions/terrain query.":walk?"VPVR 0.6.73 LEFT STICK 30S | isolated planar camera movement | seated | no collisions/terrain query | fixed baseline; legacy left joystick, neutral arm.":slowYaw?"VPVR 0.6.72 SCOPED OVERRIDE 120S LIVE QUEST | exact override-only transient; wait for already-armed verified native request, bounded read-only 24ms recovery; strict stock guard and all pair proofs retained.":preciseConsumer?"VPVR 0.6.47 VISUAL-GATED STILL FIRST PERSON LIVE QUEST | precise waits | 15s preparation | confirm visible garden with second Ctrl+F11 | 5s trial, seated, DO NOT TURN HEAD.":preciseStockReturn?"VPVR 0.6.42 DUAL PRECISE FIRST PERSON LIVE QUEST | native poll + natural stock projection wait, both 2ms one-shot | 15s preparation | 1280x720 | 5s display, seated, DO NOT TURN HEAD | unchanged verification.":precisePoll?"VPVR 0.6.41 PRECISE FIRST PERSON LIVE QUEST | native poll high-resolution 2ms one-shot | 15s preparation | 1280x720 | 5s display, seated, DO NOT TURN HEAD | unchanged verification.":fastLive?"VPVR 0.6.40 FAST FIRST PERSON LIVE QUEST | native QPC and host poll timings | 15s preparation before scene initialization | 1280x720 | 5s display, seated, DO NOT TURN HEAD | no artificial inter-pair pause, reusable CPU upload scratch, strict unchanged verification.":livePreview?"VPVR 0.6.37 FIRST PERSON LIVE QUEST | 1280x720 | max 5s display, seated, DO NOT TURN HEAD. Single scene-runtime pose mailbox; verified optical pairs only.":optics?"VPVR 0.6.36 FIRST PERSON + QUEST OPTICS | MONITOR ONLY 1280x720 | verify current headset tangents, capture each eye projection, await natural stock return per pair. No HMD image or locomotion.":firstPerson?"VPVR 0.6.35 FIRST PERSON + FULL HMD POSE | MONITOR ONLY 1280x720 | SteamVR pose only. Four stock warmup pairs; then horizontal calibrated eye-height stereo for 10s. No HMD image or locomotion.":headRotation?"VPVR 0.6.34 HMD FULL HEAD POSE + GARDEN STEREO | MONITOR ONLY 1280x720 | SteamVR background pose, no HMD submission. Fixed stock camera. After one beep gently turn headset left/right and slightly up/down (10s).":headPosition?"VPVR 0.6.31 HMD POSITION + GARDEN STEREO | MONITOR ONLY 1280x720 | SteamVR background pose, no HMD image, no rotation. Keep garden camera still; after one beep translate HMD gently while seated (10s).":garden?"VPVR 0.6.30 GARDEN DYNAMIC POSE | MONITOR ONLY 1280x720 | four warmup pairs then 10s moving native center with effect replay. Hold still until one START beep; gently scroll the garden camera. No menu, click or zoom until two END beeps.":"VPVR 0.6.28 PLACEMENT DYNAMIC POSE | MONITOR ONLY 1280x720 | four warmup pairs then 10s live native center | no HMD. Hold still until one START beep; then gently scroll the game camera. No purchase/cancel/zoom until two END beeps.");
        var games=Process.GetProcessesByName("Viva Pinata");if(games.Length!=1){foreach(var g in games)g.Dispose();throw new InvalidOperationException("Start exactly one game.");}
        game=games[0];if(stage!=null&&(game.Id!=stage.Pid||game.StartTime!=stage.Start))throw new OperationCanceledException("Game process changed since merchant stage.");b=game.MainModule.BaseAddress.ToInt64();if(b!=0x400000||IntPtr.Size!=8||Hash(game.MainModule.FileName)!=ExpectedSha)throw new InvalidDataException("Unknown executable/base/host.");
        Stopwatch focus=Stopwatch.StartNew();while(!stop&&!game.HasExited&&!GameFocus(game.Id)&&focus.Elapsed.TotalSeconds<20)Thread.Sleep(50);
        if(stop||game.HasExited||!GameFocus(game.Id)||StopKey())throw new OperationCanceledException("No game focus.");
        // Allow aiming via the existing headset desktop view before acquiring the VR scene or modifying game memory.
        if(livePreview)WaitLivePreparation(game,log,slowYaw);
        if(precisePoll){
          // Create and check the local timer before any game handle, scene, or hook.
          pollTimer=new LivePrecisePollTimer();
          var probe=new List<double>();
          for(int k=0;k<3;k++){long t=Stopwatch.GetTimestamp();pollTimer.WaitOnce();probe.Add((Stopwatch.GetTimestamp()-t)*1000.0/Stopwatch.Frequency);}
          Note(log,"PRECISE POLL TIMER ready=True requested_ms="+LivePrecisePollTimer.TargetMs+" startup_wait_median_ms="+N(BenchMedian(probe)));
        }
        h=OpenProcess(ReadRights|WriteRights,false,game.Id);if(h==IntPtr.Zero||!MenuOriginalSignatures(game,h,b))throw new InvalidDataException("Original signatures not intact.");
        string qpc;if(!BackbufferHook.VerifyQpc(game,h,out qpc))throw new InvalidDataException("QPC: "+qpc);
        if(livePreview){live=new LiveFirstPersonStream(game.Id,tag,fastLive,preciseConsumer,slowYaw,walk,extendedWalk,recoverWalk,retryWaitWalk);live.Start();}
        if(headPosition)head=new GardenHeadPosition(game,log,live);
        if(optics)opticalCoeffs=head.ReadOptics(log);
        ordinary=new BackbufferHook(game,h,b,true);string error;if(!ordinary.Install(out error))throw new IOException("Observer install: "+error);
        if(stage!=null){
          // Original merchant projection and center must be verified before the tester leaves it.
          Sample restoredMerchant=Capture(h,b);
          if(restoredMerchant==null||restoredMerchant.Pointer!=stage.MerchantPointer||!MerchantAnchor(h,b,restoredMerchant))throw new InvalidDataException("Original merchant anchor missing after stage 1.");
          EyeBitmap merchantOriginal=MerchantReadOriginal(game,h,b,restoredMerchant,ordinary,log);
          merchantOriginal.WriteBmp(Path.Combine(folder,"merchant_after_cleanup.bmp"));
          stage.MerchantOriginal=true;
          Note(log,"CYCLE ENTER PLACEMENT: DOUBLE BEEP. Choose one carrot, enter placement, hold still until ONE beep. Do not place yet.");
          try{Console.Beep(1040,135);Thread.Sleep(90);Console.Beep(1040,135);}catch{}
        }
        anchor=WaitPlacementAnchor(game,h,b,ordinary,log,out original,garden);
        if(firstPerson)firstPersonCenter=FirstPersonTestCenter(anchor,log);
        if(walk)walking=new GardenWalkController(firstPersonCenter,anchor.Pos,log,extendedWalk,recoverWalk);
        string msg;attemptedOrdinaryRemoval=true;removedOrdinary=ordinary.Remove(out msg);Note(log,"ORIGINAL OBSERVER CLEANUP: "+msg);if(!removedOrdinary){cleanup=false;throw new IOException("Observer cleanup unconfirmed.");}ordinary=null;
        if(!MenuOriginalSignatures(game,h,b)||!PlacementAnchor(h,b,Capture(h,b)))throw new InvalidDataException("Placement changed after baseline.");PlacementGuard(game,h,b,anchor,slowYaw?log:null,"after_baseline");
        // Existing position-only view hook, armed only inside the guarded native render scope.
        view=new ViewHook(game,h,b);projection=new EyeProjectionHook(game,h,b);capture=new BackbufferHook(game,h,b);latch=new PairLatchHook(game,h,b,false,true,true,true,headPosition,headRotation);repeat=new RenderRepeatHook(game,h,b,false,preciseConsumer?(slowYaw?LiveVisualGate.YawNativePairCap:LiveVisualGate.NativePairCap):240,true,true,true,headRotation);
        if(!view.Install(out error))throw new IOException("Scoped view: "+error);
        if(!projection.Install(out error))throw new IOException("Projection marker: "+error);
        if(!capture.Install(out error))throw new IOException("Present: "+error);
        if(!latch.Install(view.CommandAddress(),projection.CommandAddress(),capture.CommandAddress(),capture.PixelAddress(0),capture.PixelAddress(1),out error))throw new IOException("Matrix latch: "+error);
        if(!repeat.Install(latch.CommandAddress(),capture.CommandAddress(),out error))throw new IOException("Scoped repeat: "+error);
        var f0=NativePairStatus(latch);var p0=BenchStatus(capture);var r0=repeat.Info();if(r0==null)throw new IOException("Repeat baseline unreadable.");
        Stopwatch idle=Stopwatch.StartNew();while(idle.Elapsed.TotalSeconds<1.5){PlacementGuard(game,h,b,anchor,slowYaw?log:null,"idle");Thread.Sleep(10);}
        var f1=NativePairStatus(latch);var p1=BenchStatus(capture);var r1=repeat.Info();if(r1==null)throw new IOException("Repeat baseline unreadable.");
        uint ca=unchecked(r1.HitsA-r0.HitsA),cb=unchecked(r1.HitsB-r0.HitsB),renders=unchecked(f1.Hits-f0.Hits),presents=unchecked(p1.Hits-p0.Hits);
        Note(log,"POSE COVERAGE A="+ca+" B="+cb+" camera="+renders+" present="+presents);
        if(r1.State!=0||r1.ExtraCalls!=0||renders<20||Math.Abs((double)ca+cb-renders)>3||Math.Abs((double)presents-renders)>3||view.Applications()!=0)throw new InvalidOperationException("Matrix coverage insufficient.");
        Note(log,"POSE ANCHOR raw="+anchor.Pos.Csv()+" euler="+anchor.Euler.Csv()+" quaternion="+anchor.Rot.Csv()+" view="+SurveyMatrixCsv(anchor.View));
        double half=(float)((live!=null?live.RenderHalfIpdMeters:HalfIpdMeters)*StereoScale);
        if(live!=null)Note(log,"LIVE RENDER STEREO calibration="+live.OpticsCalibration+" ipd_m="+N(2*live.RenderHalfIpdMeters)+" half_eye_world_units="+N(half));
        double[] coeff={MerchantStockProjection[0],MerchantStockProjection[5],0,0};
        int pairLimit=extendedWalk?LiveVisualGate.WalkExtendedPairCap:walk?LiveVisualGate.WalkPairCap:preciseConsumer?(slowYaw?LiveVisualGate.YawNativePairCap:LiveVisualGate.NativePairCap):240;double producerLimit=extendedWalk?LiveVisualGate.WalkExtendedProducerSeconds:walk?LiveVisualGate.WalkProducerSeconds:preciseConsumer?(slowYaw?LiveVisualGate.YawProducerSeconds:LiveVisualGate.ProducerSeconds):10;
        for(int i=1;i<=pairLimit&&(i<=4||active.Elapsed.TotalSeconds<producerLimit);i++){
          if(live!=null&&live.DisplayComplete)break;
          long pairStart=fastLive?Stopwatch.GetTimestamp():0;
          BenchGuard(game,h,b,anchor.Pointer,"before_pair",i);if(headPosition)PlacementGuard(game,h,b,anchor,slowYaw?log:null,"before_pair_"+i);bool lr=i%2==1,replay=i>=3;double a=lr?half:-half,c=-a;
          long viewStart=view.Applications();var initial=NativePairStatus(latch);var pre=BenchStatus(capture);var initialMatrix=latch.MatrixInfo();
          if(initialMatrix==null||initialMatrix.Active!=0||initialMatrix.Pending!=0||initialMatrix.Error!=0||initialMatrix.Restores!=2u*(uint)(i-1)||initialMatrix.Shifts!=initialMatrix.Restores||pre.Captures!=2u*(uint)(i-1))throw new InvalidDataException("Previous native pose scope not closed.");
          uint expected=unchecked(pre.Captures+1u);long projStart=projection.Applications();
          V headOffset=new V(0,0,0),walkOffset=new V(0,0,0);
          if(headPosition&&i>4){
            if(slowYaw){
              // Previous pair is fully restored (checked above). No arm or latch
              // request while waiting for a fresh mailbox pose. Retry same pair ID.
              if(live.DisplayComplete)break;
              if(live.ConsumerEnded)throw new OperationCanceledException("Live consumer ended before next pose request.");
              if(poseMailboxWait!=null&&poseMailboxWait.Elapsed.TotalMilliseconds>poseMailboxWaitLimitMs)
                throw new TimeoutException("Producer HMD pose mailbox recovery deadline | "+live.PoseMailboxStatus());
              if(!head.TryNextLive(log,i,headRotation,out headOffset)){
                if(live.DisplayComplete)break;
                if(live.ConsumerEnded)throw new OperationCanceledException("Live consumer ended during pose mailbox wait.");
                if(poseMailboxWait==null){poseMailboxWait=Stopwatch.StartNew();poseMailboxHolds++;Note(log,"PRODUCER POSE WAIT pair="+i+" | "+live.PoseMailboxStatus()+" | no native arm");}
                i--;if(pollTimer!=null)pollTimer.WaitOnce();else Thread.Sleep(2);continue;
              }
              if(poseMailboxWait!=null){
                if(poseMailboxWait.Elapsed.TotalMilliseconds>poseMailboxWaitLimitMs)throw new TimeoutException("Producer HMD pose recovered after deadline; no native arm.");
                maxPoseMailboxWaitMs=Math.Max(maxPoseMailboxWaitMs,poseMailboxWait.Elapsed.TotalMilliseconds);poseMailboxResumes++;
                Note(log,"PRODUCER POSE RESUME pair="+i+" wait_ms="+N(poseMailboxWait.Elapsed.TotalMilliseconds)+" | "+live.PoseMailboxStatus());
                poseMailboxWait=null;
              }
              // Do not request one more pair after the consumer's normal stop.
              if(live.DisplayComplete)break;
              BenchGuard(game,h,b,anchor.Pointer,"pose_wait",i);PlacementGuard(game,h,b,anchor,slowYaw?log:null,"pose_wait_pair_"+i);
            }else headOffset=head.Next(log,i,headRotation);
          }
          // A held observation consumes no pair ID, capture slot or native arm.
          // The 10-second wall clock continues: a sustained hold cannot hang this test.
          if(headRotation&&i>4&&head.RotationHeld){i--;Thread.Sleep(40);continue;}
          Sample pairAnchor=anchor;Q headQ=anchor.Rot.Unit();V headEuler=anchor.Euler,firstTarget=new V(a,0,0),secondTarget=new V(c,0,0);
          if(headRotation){
            pairAnchor=Capture(h,b);
            bool anchorValid=PlacementAnchor(h,b,pairAnchor);
            if(!anchorValid||pairAnchor.Pointer!=anchor.Pointer||pairAnchor.Rot.Agreement(anchor.Rot)<0.99999||(pairAnchor.Pos-anchor.Pos).Len()>0.65){
              if(livePreview)Note(log,"LIVE STOCK ANCHOR REFUSED pair="+i+" "+LiveStockAnchorDetails(pairAnchor,anchor,anchorValid));
              // No native scope is pending. Only the two observed read
              // inconsistencies are retryable, with the exact original camera.
              // Never publish the orthographic projection or change the anchor.
              string readReason=slowYaw&&i>4&&stockReadRetries<LiveStockReadRetryLimit?LiveStockRetryReason(h,b,pairAnchor,anchor):null;
              if(readReason!=null){
                stockReadRetries++;
                bool read2D=readReason=="observed_2d_projection";if(read2D)stockRead2D++;
                Sample reread=RetryLiveStockRead(game,h,b,anchor,log,i,pollTimer,readReason);
                if(reread!=null){
                  stockReadRecovered++;if(read2D)stockRead2DRecovered++;
                  if(live.DisplayComplete)break;
                  if(live.ConsumerEnded)throw new OperationCanceledException("Live consumer ended during stock matrix read.");
                  BenchGuard(game,h,b,anchor.Pointer,"stock_read_return",i);pairAnchor=reread;
                }
                else throw new InvalidDataException("Stock camera matrix/projection did not recover; no full pose request.");
              }else throw new InvalidDataException("Stock anchor moved; no full pose request.");
            }
            headEuler=i>4?head.TargetEuler:pairAnchor.Euler;
            headQ=i>4?head.TargetRotation:Q.FromEulerXYZ(headEuler);
            if(walk&&i>4)walkOffset=walking.Step(live.SampleWalkInput(),headQ,firstPersonCenter,pairAnchor.Pos,headOffset,half,i,log);
            V headRightAxis=headQ.Rotate(new V(1,0,0)),center=(firstPerson&&i>4?firstPersonCenter:pairAnchor.Pos)+headOffset+walkOffset;
            firstTarget=RoundedHeadPosition(center-headRightAxis*a);secondTarget=RoundedHeadPosition(center-headRightAxis*c);
            if(!latch.ConfigureHeadRotationScope(pairAnchor,firstTarget,secondTarget,headQ,firstPerson&&i>4))throw new IOException("Full pose baseline publication refused.");
          }
          bool useOptics=optics&&i>4;
          double[] firstCoefficients=useOptics?opticalCoeffs[lr?1:2]:coeff,secondCoefficients=useOptics?opticalCoeffs[lr?2:1]:coeff;
          if(useOptics)opticalReturnSafe=false;
          LiveNativePollTiming poll=fastLive&&i>4?new LiveNativePollTiming(pollTimer):null;
          long poseReady=Stopwatch.GetTimestamp();
          if(!repeat.Arm(anchor.Pointer,expected,(uint)i))throw new IOException("Scoped repeat arm refused.");
          // Native latch samples center and quaternion and converts signed shifts to world targets.
          if(!latch.Request(anchor.Pointer,firstTarget,secondTarget,headRotation?headEuler:headOffset,firstCoefficients,secondCoefficients))throw new IOException("Matrix latch request refused.");
          var proof=DynamicRepeatProof(game,h,b,anchor.Pointer,repeat,poll,i,latch,expected,scopedOverride,log);Stopwatch quiesce=Stopwatch.StartNew();while(proof.Active!=0&&quiesce.Elapsed.TotalMilliseconds<500){Thread.Sleep(2);proof=repeat.Info();if(proof==null)throw new IOException("Repeat status unavailable.");}if(proof.Active!=0)throw new IOException("Native wrapper still active; no image read.");rawCalls=proof.ExtraCalls;long nativeDone=fastLive?Stopwatch.GetTimestamp():0;
          var ls=NativePairStatus(latch);var bs=BenchStatus(capture);var fs=ls.LeftCapture;var matrix=latch.MatrixInfo();
          Note(log,"POSE NATIVE pair="+i+" "+proof.Describe()+" | "+proof.OriginDescribe()+" | "+proof.ReplayDescribe()+" | "+proof.TraceDescribe());
          if(matrix==null)throw new IOException("Matrix record unreadable.");shifts=matrix.Shifts;restores=matrix.Restores;
          Note(log,"POSE SCOPE pair="+i+" active="+matrix.Active+" pending="+matrix.Pending+" error="+matrix.Error+" shifts="+shifts+" restores="+restores+" first_raw="+matrix.FirstRaw.Csv()+" second_raw="+matrix.SecondRaw.Csv()+" return_raw_first="+matrix.FirstReturnRaw.Csv()+" return_raw_second="+matrix.SecondReturnRaw.Csv()+" view_apps="+(view.Applications()-viewStart));
          Note(log,"POSE RETURN first pair="+i+" "+MatrixReturnDescribe(matrix.FirstReturn));
          Note(log,"POSE RETURN second pair="+i+" "+MatrixReturnDescribe(matrix.SecondReturn)+" natural_restores="+matrix.NaturalRestores);if(headRotation)Note(log,"HMD RAW RETURN pair="+i+" "+latch.HeadReturnRaw());
          Note(log,"POSE BASE FIRST pair="+i+" "+SurveyMatrixCsv(matrix.FirstBase));
          Note(log,"POSE BASE SECOND pair="+i+" "+SurveyMatrixCsv(matrix.SecondBase));
          if(matrix.Active!=0||matrix.Pending!=0||matrix.Permit!=0||matrix.Error!=0||shifts!=2u*(uint)i||restores!=shifts||view.Applications()-viewStart<2||proof.State!=3){
            // Preserve the actual count-verified first Present even when the scope or matrix proof refused.
            if(bs.State==3&&bs.CapturedEye==1)MatrixFailureShot(capture,bs,1,0,expected,folder,log,i);
            else if(bs.State==3&&bs.CapturedEye==2){MatrixFailureShot(capture,fs,1,0,expected,folder,log,i);MatrixFailureShot(capture,bs,2,1,unchecked(expected+1u),folder,log,i);}
            if(matrix.Error==17)throw new InvalidDataException("Pose scope closed, but captured Present did not retain the expected eye transform; no additional request.");
            throw new InvalidDataException("Native pose scope restoration / application proof failed.");
          }
          if(ls.State!=3||ls.Error!=0||ls.PairsArmed!=unchecked(initial.PairsArmed+1u)||fs==null||fs.State!=3||fs.Eye!=1||fs.CapturedEye!=1||fs.Captures!=expected||ls.ExpectedLeftCount!=expected||bs.State!=3||bs.Eye!=2||bs.CapturedEye!=2||bs.Captures!=unchecked(expected+1u)||fs.Width!=1280||fs.Height!=720||bs.Width!=1280||bs.Height!=720||projection.Applications()<=projStart||projection.LastEye()!=2)throw new InvalidDataException("Native capture chronology/slot proof failed.");
          if(proof.State!=3||proof.Active!=0||proof.ExtraCalls!=(uint)i||proof.ExpectedLeft!=expected||(proof.Site!=1&&proof.Site!=2)||proof.Error!=0||proof.BeginHr!=0||proof.TestHr!=0||proof.LeftCount!=fs.Captures||proof.RightCount!=bs.Captures||proof.LeftFrame!=ls.LeftFrame||proof.RightFrame!=ls.RightFrame||unchecked(proof.RightPresent-proof.LeftPresent)!=1u||!proof.OriginGood(expected,ls.LeftFrame,ls.RightFrame)||!proof.ReplayGood(replay))throw new InvalidDataException("Matrix native origin/device/replay proof refused.");
          bool traceValid=true;foreach(int offset in new[]{0,3,6,9,13,15,17,19,21,23}){uint q=proof.Trace[offset];if(q!=uint.MaxValue&&q>256u)traceValid=false;}if(!traceValid)throw new InvalidDataException("Matrix queue trace refused.");
          if(!MatrixBaseMatches(matrix.FirstBase,matrix.SecondBase)||!matrix.FirstRaw.Good()||!matrix.SecondRaw.Good()||(matrix.FirstRaw-matrix.SecondRaw).Len()>0.01||(ViewPosition(matrix.FirstBase)-matrix.FirstRaw).Len()>0.02||(ViewPosition(matrix.SecondBase)-matrix.SecondRaw).Len()>0.02)throw new InvalidDataException("Native base matrix or raw camera mismatch.");
          long readStart=fastLive?Stopwatch.GetTimestamp():0;
          EyeBitmap first=capture.ReadImageAt(fs,1,0),second=capture.ReadImageAt(bs,2,1);var lp=capture.ReadProfile(fs,1);var rp=capture.ReadProfile(bs,2);
          long readDone=fastLive?Stopwatch.GetTimestamp():0;
          if(!SamePendingPair(ls,bs,NativePairStatus(latch),BenchStatus(capture)))throw new InvalidDataException("Pair changed before diagnostic save.");
          // Save count-verified images even if later geometry/visual checks fail.
          var diagnostic=new SeriesSample{Index=i,Mode="UNVERIFIED_"+(lr?"LR":"RL"),Left=lr?first:second,Right=lr?second:first};pending=diagnostic;
          if(useOptics)Note(log,"QUEST OPTICS CAPTURE pair="+i+" order="+(lr?"LR":"RL")+" first_proj="+SurveyMatrixCsv(lp.Projection)+" second_proj="+SurveyMatrixCsv(rp.Projection));
          if((headRotation?(!HeadRotationEyeMatches(lp,anchor.Pointer,headQ,firstTarget,useOptics?firstCoefficients:null)||!HeadRotationEyeMatches(rp,anchor.Pointer,headQ,secondTarget,useOptics?secondCoefficients:null)):headPosition?(!HeadPositionEyeMatches(lp,matrix.FirstBase,anchor.Pointer,a,headOffset)||!HeadPositionEyeMatches(rp,matrix.SecondBase,anchor.Pointer,c,headOffset)):(!MatrixEyeMatches(lp,matrix.FirstBase,anchor.Pointer,a)||!MatrixEyeMatches(rp,matrix.SecondBase,anchor.Pointer,c)))||rp.Start<lp.End||!SamePendingPair(ls,bs,NativePairStatus(latch),BenchStatus(capture)))throw new InvalidDataException("Captured image did not retain the exact matrix shift.");
          BenchGuard(game,h,b,anchor.Pointer,"after_native_pair",i);
          if(headRotation){
            Sample restored=useOptics?WaitQuestOpticalStockReturn(game,h,b,pairAnchor,firstCoefficients,secondCoefficients,log,i,preciseStockReturn?pollTimer:null):Capture(h,b);
            if(!PlacementAnchor(h,b,restored)||restored.Pointer!=pairAnchor.Pointer||!Equal(restored.RawPosition,pairAnchor.RawPosition)||!Equal(restored.RawEuler,pairAnchor.RawEuler)||!Equal(restored.Rot.Bytes(),pairAnchor.Rot.Bytes())||!MatrixBaseMatches(restored.View,pairAnchor.View))throw new InvalidDataException("Host full pose restoration unconfirmed.");
            Note(log,"HMD ROTATION VERIFIED pair="+i+" target_q="+headQ.Csv()+" original_raw_pose_restored=True");
            if(useOptics){opticalReturnSafe=true;opticalVerified++;}
          }
          if(headPosition){V midpoint=(ViewPosition(lp.View)+ViewPosition(rp.View))*0.5;V requestedCenter=firstPerson&&i>4?firstPersonCenter+walkOffset:matrix.FirstRaw;double errorDistance=(midpoint-(requestedCenter+headOffset)).Len();if(errorDistance>0.01)throw new InvalidDataException("HMD midpoint mismatch.");Note(log,"HMD MIDPOINT pair="+i+" raw_center="+matrix.FirstRaw.Csv()+" requested_center="+requestedCenter.Csv()+" requested_offset="+headOffset.Csv()+" actual_midpoint="+midpoint.Csv()+" error_units="+N(errorDistance)+" sample_to_verify_ms="+N((Stopwatch.GetTimestamp()-poseReady)*1000.0/Stopwatch.Frequency));}
          if(!first.Varied()||!second.Varied()||(garden?(!InspectMenuVisual(first).GardenHud||!InspectMenuVisual(second).GardenHud):(!PlacementVisual(InspectMenuVisual(first))||!PlacementVisual(InspectMenuVisual(second)))))throw new InvalidDataException(garden?"Both eyes must show ordinary garden.":"Both eyes must show placement.");
          EyeBitmap left=lr?first:second,right=lr?second:first;double diff=BenchDifference(left,right);
          // Rain/particles can produce differences without parallax; the BMPs must be inspected.
          if(diff<0.01)throw new InvalidDataException("Identical image despite matrix shift.");
          verified++;if(walk&&i>4)walking.VerifyPair(walkOffset);if(proof.ReplayResult==12)empty++;if(replay&&proof.ReplayResult==9){positive++;records+=proof.AppliedCount;}
          diagnostic.Mode=(proof.ReplayResult==12?"EMPTY_":replay?"REPLAY_":"CTRL_")+(lr?"LR":"RL");
          V nowCenter=headPosition?headOffset+walkOffset:matrix.FirstRaw;
          if(i<=4){AddSoakSample(samples,diagnostic);moveOrigin=nowCenter;previousCenter=nowCenter;}
          else{motionPairs++;double step=(nowCenter-previousCenter).Len();if(step>0.02||(headRotation&&head.AngleStep>0.15)){moving++;if(garden&&replay&&proof.ReplayResult==9){if(lr){if(movingReplayLR++==0)AddSoakSample(samples,diagnostic);}else{if(movingReplayRL++==0)AddSoakSample(samples,diagnostic);}}}totalMove+=step;maxStep=Math.Max(maxStep,step);maxMove=Math.Max(maxMove,(nowCenter-moveOrigin).Len());previousCenter=nowCenter;last[lr?0:1]=diagnostic;if(active.Elapsed.TotalSeconds>=nextSample&&nextSample<10){AddSoakSample(samples,diagnostic);nextSample+=2;}}
          pending=null;
          if(live!=null&&useOptics){bool sent=live.Publish(left,right,head.RenderPose,i);if(perf!=null)perf.Record(i,sent,pairStart,poseReady,nativeDone,readStart,readDone,Stopwatch.GetTimestamp(),head.RenderPose.Stamp,lp,rp,poll);if(i==5)AddSoakSample(samples,diagnostic);}
          Note(log,"POSE VERIFIED pair="+i+" order="+(lr?"LR":"RL")+" center="+ViewPosition(matrix.FirstBase).Csv()+" first_eye="+ViewPosition(lp.View).Csv()+" second_eye="+ViewPosition(rp.View).Csv()+" diff_pct="+N(diff)+" between_ms="+N((rp.Start-lp.End)*1000.0/Stopwatch.Frequency)+" base_view="+SurveyMatrixCsv(matrix.FirstBase)+" active_s="+N(active.Elapsed.TotalSeconds)+" center_max_move="+N(maxMove));
          if(i==4){if(headPosition){
            if(slowYaw){
              // Also cover the neutral mark: the fourth native pair is closed.
              Stopwatch markWait=Stopwatch.StartNew();bool markHeld=false;
              while(!head.TryMarkLive(anchor,log,firstPerson)){
                if(!markHeld){markHeld=true;poseMailboxHolds++;Note(log,"PRODUCER NEUTRAL WAIT | "+live.PoseMailboxStatus()+" | no native arm");}
                BenchGuard(game,h,b,anchor.Pointer,"pose_wait",i);PlacementGuard(game,h,b,anchor,slowYaw?log:null,"pose_wait_pair_"+i);
                if(live.ConsumerEnded||markWait.Elapsed.TotalMilliseconds>poseMailboxWaitLimitMs)throw new TimeoutException("Producer HMD neutral mailbox recovery deadline | "+live.PoseMailboxStatus());
                if(pollTimer!=null)pollTimer.WaitOnce();else Thread.Sleep(2);
              }
              if(markHeld){if(markWait.Elapsed.TotalMilliseconds>poseMailboxWaitLimitMs)throw new TimeoutException("Producer HMD neutral pose recovered after deadline.");maxPoseMailboxWaitMs=Math.Max(maxPoseMailboxWaitMs,markWait.Elapsed.TotalMilliseconds);poseMailboxResumes++;Note(log,"PRODUCER NEUTRAL RESUME wait_ms="+N(markWait.Elapsed.TotalMilliseconds));}
            }else head.Mark(anchor,log,firstPerson);Note(log,walk?"LIVE WALK START: wait for visible garden and one start cue, stick centered, then move gently while seated.":slowYaw?"LIVE PREVIEW START: wait for the real garden and one start cue. No second Ctrl+F11. Keep seated; no game camera input.":preciseConsumer?"LIVE PREVIEW START: low beep. Hold still until real garden appears in HMD; then press/release Ctrl+F11 again in game. Wait for high signal; keep still throughout trial.":livePreview?"LIVE READY: ONE BEEP. Keep your headset still; 5 seconds of display, stop immediately if uncomfortable.":firstPerson?"FIRST PERSON READY: ONE BEEP. Calibrated eye-height stereo; gently look around while seated, no game input. 10 seconds.":headRotation?"HMD ROTATE READY: ONE BEEP. Gently turn headset left/right and slightly look up/down while seated, no game camera input. 10 seconds.":"HMD MOVE READY: ONE BEEP. Move headset gently sideways and forward/back while seated, do not move game camera. 10 seconds.");}else if(garden)Note(log,"GARDEN MOVE READY: ONE BEEP. Scroll garden camera for 10 seconds, no zoom, menu or click.");else Note(log,stage!=null?"CYCLE MOVE READY: ONE BEEP. Scroll for 10 seconds, no click, purchase, zoom or cancel. Then HOLD STILL until the next double beep.":"DYNAMIC READY: gently scroll camera for 10 seconds, no click, purchase, zoom or cancel.");if(!slowYaw)try{Console.Beep(preciseConsumer?660:880,140);}catch{}active.Start();}
          if(i>=4&&!fastLive){Stopwatch delay=Stopwatch.StartNew();while(delay.ElapsedMilliseconds<(livePreview?10:40)&&active.Elapsed.TotalSeconds<10){BenchGuard(game,h,b,anchor.Pointer);Thread.Sleep(5);}}
        }
        if(preciseConsumer&&live!=null&&!live.DisplayComplete&&!stop)Note(log,"LIVE PRODUCER BUDGET ENDED before confirmed trial completion | pair_limit="+pairLimit+" seconds_limit="+N(producerLimit));
        active.Stop();complete=active.Elapsed.TotalSeconds>=10&&motionPairs>=20&&moving>=3&&(headRotation?head!=null&&head.RotationMoving>=3&&head.MaxAngle>=8:maxMove>=1.0)&&verified==rawCalls&&(!headPosition||(head!=null&&head.NeutralReady&&head.Samples==motionPairs&&(headRotation||head.MaxMeters>=0.08)));
      }catch(Exception e){if(log!=null)Note(log,"POSE STOP: "+e.GetType().Name+": "+e.Message);else Console.WriteLine(e.Message);}
      finally{
        active.Stop();
        if(walking!=null&&log!=null)Note(log,"WALK SUMMARY "+walking.Describe());
        if(slowYaw&&log!=null){
          if(scopedOverride!=null)Note(log,"SCOPED OVERRIDE SUMMARY holds="+scopedOverride.Holds+" resumes="+scopedOverride.Resumes+" max_ms="+N(scopedOverride.MaxMs)+" limit="+LiveScopedOverrideSurvey.Limit+" deadline_ms="+LiveScopedOverrideSurvey.DeadlineMs);
          if(poseMailboxWait!=null)maxPoseMailboxWaitMs=Math.Max(maxPoseMailboxWaitMs,poseMailboxWait.Elapsed.TotalMilliseconds);
          Note(log,"LIVE STOCK READ SUMMARY retries="+stockReadRetries+" recovered="+stockReadRecovered+" observed_2d="+stockRead2D+" observed_2d_recovered="+stockRead2DRecovered+" limit="+LiveStockReadRetryLimit+" deadline_ms="+N(LiveStockReadDeadlineMs));
          Note(log,"PRODUCER POSE MAILBOX SUMMARY holds="+poseMailboxHolds+" resumes="+poseMailboxResumes+" max_wait_ms="+N(maxPoseMailboxWaitMs)+" wait_limit_ms="+N(poseMailboxWaitLimitMs));
        }
        // Clear scene before touching game hook cleanup. Consumer never accesses game memory.
        if(live!=null){try{liveJoined=live.Finish();if(log!=null)Note(log,"LIVE TRANSPORT SUMMARY joined="+liveJoined+" "+live.Describe());}catch(Exception e){liveJoined=false;if(log!=null)Note(log,"LIVE CLEANUP: "+e.Message);}}
        AddSoakSample(samples,last[0]);AddSoakSample(samples,last[1]);AddSoakSample(samples,pending);
        if(ordinary!=null&&!attemptedOrdinaryRemoval)try{string msg;cleanup=ordinary.Remove(out msg)&&cleanup;if(log!=null)Note(log,"OBSERVER CLEANUP: "+msg);}catch(Exception e){cleanup=false;if(log!=null)Note(log,e.Message);}
        if(attemptedOrdinaryRemoval&&!removedOrdinary)cleanup=false;
        // Disable the latch before freeing the repeat status which it reads.
        // The repeat wrapper still restores any outstanding shift on return.
        bool producerSafe=true,captureSafe=true;
        if(latch!=null)try{producerSafe=latch.Disable();}catch{producerSafe=false;}
        if(repeat!=null)try{bool disabled=repeat.Disable();var s=repeat.Info();if(s!=null)rawCalls=s.ExtraCalls;if(producerSafe){string msg;producerSafe=repeat.Remove(out msg);if(log!=null)Note(log,"POSE REPEAT CLEANUP: "+msg+" disabled="+disabled);}else if(log!=null)Note(log,"Repeat retained because latch disable was unconfirmed.");}catch(Exception e){producerSafe=false;if(log!=null)Note(log,e.Message);}
        if(latch!=null)try{var s=latch.MatrixInfo();if(s!=null){shifts=s.Shifts;restores=s.Restores;scopeSafe=s.Active==0&&s.Pending==0&&(s.Error==0||s.Error==17||s.Error==18||s.Error==20)&&shifts==restores;}else scopeSafe=rawCalls==0;if(log!=null)Note(log,"POSE SCOPE FINAL shifts="+shifts+" restores="+restores+" safe="+scopeSafe);}catch{scopeSafe=false;}
        if(producerSafe&&latch!=null)try{string msg;producerSafe=latch.Remove(out msg);if(log!=null)Note(log,"POSE LATCH CLEANUP: "+msg);}catch(Exception e){producerSafe=false;if(log!=null)Note(log,e.Message);}
        if(!producerSafe){cleanup=false;if(capture!=null)try{capture.DisableCapture();}catch{}if(projection!=null)try{projection.Disable();}catch{}if(view!=null)try{view.Disable();}catch{}if(log!=null)Note(log,"Dependency memory retained; restart the game.");}
        else{
          if(capture!=null)try{string msg;captureSafe=capture.Remove(out msg);cleanup=cleanup&&captureSafe;if(log!=null)Note(log,"PRESENT CLEANUP: "+msg);}catch{captureSafe=false;cleanup=false;}
          if(projection!=null)try{if(captureSafe){string msg=projection.Remove();if(log!=null)Note(log,"PROJECTION CLEANUP: "+msg);if(!msg.Contains("hook removed")&&!msg.Contains("no allocated hook")&&!game.HasExited)cleanup=false;}else{projection.Disable();cleanup=false;}}catch{cleanup=false;}
          if(view!=null)try{string msg=view.Remove();if(log!=null)Note(log,"SCOPED VIEW CLEANUP: "+msg);if(!msg.Contains("hook removed")&&!msg.Contains("no hook installed")&&!msg.Contains("pages freed")&&!game.HasExited)cleanup=false;}catch{cleanup=false;}
        }
        if(cleanup&&h!=IntPtr.Zero&&game!=null&&!game.HasExited)try{cleanup=MenuOriginalSignatures(game,h,b);if(log!=null)Note(log,"ORIGINAL SIGNATURES RECHECK: "+cleanup);}catch{cleanup=false;}
        if(cleanup&&folder!=null)try{if(original!=null)original.WriteBmp(Path.Combine(folder,garden?"garden_original.bmp":"placement_original.bmp"));foreach(var s in samples){string suffix=s.Index.ToString("D2",Inv)+"_"+s.Mode+".bmp";s.Left.WriteBmp(Path.Combine(folder,"left_"+suffix));s.Right.WriteBmp(Path.Combine(folder,"right_"+suffix));}}catch(Exception e){saved=false;if(log!=null)Note(log,e.Message);}
        if(optics&&!opticalReturnSafe&&cleanup&&anchor!=null&&h!=IntPtr.Zero&&game!=null&&!game.HasExited)try{
          Sample finalProjection=Capture(h,b);opticalReturnSafe=PlacementAnchor(h,b,finalProjection)&&finalProjection.Pointer==anchor.Pointer;
          if(log!=null)Note(log,"QUEST OPTICS FINAL STOCK RETURN confirmed="+opticalReturnSafe);
        }catch{opticalReturnSafe=false;}
        if(headPosition&&head!=null){try{head.Dispose();}catch(Exception e){cleanup=false;if(log!=null)Note(log,"HMD CLEANUP: "+e.Message);}}
        if(pollTimer!=null)try{pollTimer.Dispose();if(log!=null)Note(log,"PRECISE POLL TIMER closed=True");}catch(Exception e){saved=false;if(log!=null)Note(log,"PRECISE POLL TIMER cleanup failed: "+e.Message);}
        // Write timing rows only after stopping the compositor and restoring game hooks.
        if(perf!=null)try{perf.Save();if(log!=null)Note(log,"FAST PRODUCER TIMING rows="+perf.Count+" saved=True");}catch(Exception e){saved=false;if(log!=null)Note(log,"FAST PRODUCER TIMING save failed: "+e.Message);}
        if(log is LiveTraceWriter)Note(log,"PRODUCER TRACE IO SUMMARY "+((LiveTraceWriter)log).Describe());
        if(log!=null){string outcome=!cleanup?"CLEANUP_UNCONFIRMED":!scopeSafe?"POSE_SCOPE_UNCONFIRMED":complete&&saved&&!stop&&rawCalls==(uint)verified&&shifts==2u*rawCalls&&restores==shifts?(headRotation?(movingReplayLR>0&&movingReplayRL>0?"HMD_ROTATION_REPLAY_BOTH_ORDERS":"HMD_ROTATION_MOTION_ONLY"):headPosition?(movingReplayLR>0&&movingReplayRL>0?"HMD_POSITION_REPLAY_BOTH_ORDERS":"HMD_POSITION_MOTION_ONLY"):garden?(movingReplayLR>0&&movingReplayRL>0?"GARDEN_DYNAMIC_REPLAY_BOTH_ORDERS":"GARDEN_DYNAMIC_MOTION_ONLY"):"POSE_DYNAMIC_MOTION_VERIFIED"):(headRotation?"HMD_ROTATION_INCOMPLETE":headPosition?"HMD_POSITION_INCOMPLETE":garden?"GARDEN_DYNAMIC_INCOMPLETE":"POSE_INCOMPLETE");Note(log,"POSE SUMMARY active_s="+N(active.Elapsed.TotalSeconds)+" motion_pairs="+motionPairs+" moving_pairs="+moving+" max_displacement="+N(maxMove)+" max_step="+N(maxStep)+" total_path="+N(totalMove)+" verified="+verified+" native_calls="+rawCalls+" shifts="+shifts+" restores="+restores+" positive_replay="+positive+" empty="+empty+" restored_records="+records+" cleanup="+cleanup+" samples_saved="+saved);if(garden)Note(log,"GARDEN MOVING REPLAY LR="+movingReplayLR+" RL="+movingReplayRL+" (positive queue replay on moving-center pairs only)");if(headPosition&&head!=null)Note(log,"HMD POSITION SUMMARY samples="+head.Samples+" max_displacement_m="+N(head.MaxMeters)+" provisional_units_per_m="+N(StereoScale)+" rotation_applied="+headRotation+" no_submission="+(!livePreview));if(headRotation&&head!=null)Note(log,"HMD ROTATION SUMMARY max_angle_deg="+N(head.MaxAngle)+" rotating_pairs="+head.RotationMoving+" max_observed_deg="+N(head.MaxObservedAngle)+" held_samples="+head.HeldSamples+" resumes="+head.RotationResumes);if(headRotation&&head!=null&&head.HeldSamples>0&&(outcome=="HMD_ROTATION_REPLAY_BOTH_ORDERS"||outcome=="HMD_ROTATION_MOTION_ONLY"))outcome+="_WITH_HOLDS";if(firstPerson&&outcome.StartsWith("HMD_ROTATION_",StringComparison.Ordinal))outcome="FIRST_PERSON_"+outcome.Substring("HMD_ROTATION_".Length);if(optics){Note(log,"QUEST OPTICS SUMMARY verified="+opticalVerified+" motion_pairs="+motionPairs+" stock_return_confirmed="+opticalReturnSafe);if(cleanup&&scopeSafe&&!opticalReturnSafe)outcome="OPTICAL_RETURN_UNCONFIRMED";else if(outcome.StartsWith("FIRST_PERSON_",StringComparison.Ordinal))outcome=opticalVerified==motionPairs?"FIRST_PERSON_OPTICS_"+outcome.Substring("FIRST_PERSON_".Length):"FIRST_PERSON_OPTICS_INCOMPLETE";}if(livePreview&&cleanup&&scopeSafe&&opticalReturnSafe){if(!liveJoined||(live!=null&&!live.Cleaned))outcome="LIVE_CLEANUP_UNCONFIRMED";else outcome=live!=null&&live.CompletedSuccessfully&&saved&&!stop&&rawCalls==(uint)verified&&shifts==restores&&shifts==2u*rawCalls&&opticalVerified==motionPairs?"FIRST_PERSON_LIVE_PREVIEW_COMPLETE":"FIRST_PERSON_LIVE_PREVIEW_INCOMPLETE";}Note(log,"FINAL OUTCOME: "+outcome+" | visual parallax still requires BMP review; "+(livePreview?"live compositor submission; user must confirm display":headPosition?"HMD tracking only, no submission":"no HMD"));log.Dispose();if(!slowYaw&&stage==null&&(outcome=="POSE_DYNAMIC_MOTION_VERIFIED"||outcome=="GARDEN_DYNAMIC_REPLAY_BOTH_ORDERS"||outcome=="GARDEN_DYNAMIC_MOTION_ONLY"||outcome=="HMD_POSITION_REPLAY_BOTH_ORDERS"||outcome=="HMD_POSITION_MOTION_ONLY"||outcome.StartsWith("HMD_ROTATION_REPLAY_BOTH_ORDERS",StringComparison.Ordinal)||outcome.StartsWith("HMD_ROTATION_MOTION_ONLY",StringComparison.Ordinal)||outcome.StartsWith("FIRST_PERSON_REPLAY_BOTH_ORDERS",StringComparison.Ordinal)||outcome.StartsWith("FIRST_PERSON_MOTION_ONLY",StringComparison.Ordinal)||outcome.StartsWith("FIRST_PERSON_OPTICS_REPLAY_BOTH_ORDERS",StringComparison.Ordinal)||outcome.StartsWith("FIRST_PERSON_OPTICS_MOTION_ONLY",StringComparison.Ordinal)||outcome=="FIRST_PERSON_LIVE_PREVIEW_COMPLETE"))try{Console.Beep(1040,130);Thread.Sleep(90);Console.Beep(1040,130);}catch{}}
        if(stage!=null){
          stage.Verified=verified;stage.Moving=moving;stage.Shifts=shifts;stage.Restores=restores;stage.PositiveReplay=positive;stage.MaxMove=maxMove;stage.Cleanup=cleanup;stage.ScopeSafe=scopeSafe;
          try{stage.Ready=stage.MerchantOriginal&&complete&&saved&&cleanup&&scopeSafe&&!stop&&rawCalls==(uint)verified&&shifts==2u*rawCalls&&restores==shifts&&anchor!=null&&h!=IntPtr.Zero&&game!=null&&!game.HasExited&&GameFocus(game.Id)&&!StopKey()&&CurrentGarden(h,b,anchor.Pointer)&&MenuOriginalSignatures(game,h,b);if(stage.Ready)stage.PlacementPointer=anchor.Pointer;}catch{stage.Ready=false;}
        }
        if(h!=IntPtr.Zero)CloseHandle(h);if(game!=null)game.Dispose();Console.CancelKeyPress-=handler;
      }
    }
  }
}
