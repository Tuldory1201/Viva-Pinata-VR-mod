// 0.6.37: bounded seated first-person live preview. The consumer owns all OpenVR
// and D3D11 resources. Only count/geometry/projection-verified image pairs enter its mailbox.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
namespace VivaPinataVR {
  public static partial class CameraProbe {
    sealed class LivePoseSnapshot {
      public readonly float[] Matrix;public readonly long Stamp;public readonly int PredictionMs;
      public LivePoseSnapshot(float[] matrix,long stamp,int predictionMs=0){Matrix=(float[])matrix.Clone();Stamp=stamp;PredictionMs=predictionMs;}
    }
    sealed class LiveFirstPersonFrame {
      public EyeBitmap Left,Right;public LivePoseSnapshot Pose;public long Completed;public int Pair;
    }
    sealed class LiveFirstPersonTextures:IDisposable {
      public IntPtr Left,Right;
      public LiveFirstPersonTextures(PreviewD3D d,LiveFirstPersonFrame frame,bool reuseRgba){try{Left=d.MakeTexture(frame.Left,reuseRgba);Right=d.MakeTexture(frame.Right,reuseRgba);}catch{Dispose();throw;}}
      public void Dispose(){PreviewD3D.Release(ref Right);PreviewD3D.Release(ref Left);}
    }
    sealed class LiveFirstPersonStream {
      readonly int gameId;readonly string tag;readonly bool optimized,preciseConsumer;readonly LiveYawProof yaw;readonly LiveVisualGate visualGate;readonly object gate=new object();
      Thread worker;LivePoseSnapshot latestPose;LiveFirstPersonFrame latestFrame;
      readonly object renderPoseGate=new object();PreviewRuntime renderRuntime;float[] renderDirectAnchor;
      int directRenderSamples,directRenderExpired,rejectedRenderPair,preWaitFreshHolds;
      // Most post-WaitGetPoses rejections in 0.6.63 were repeated pairs.
      // Avoid opening a compositor wait when that already submitted pair is
      // likely to fail; no change to the fresh-pair or restart paths.
      const int RepeatLookaheadMs=10;
      int repeatPreflightPair,repeatPreflightChecks,repeatPreflightHolds,repeatPreflightWaits,
          repeatPreflightCurrentRejects,repeatPreflightForecastRejects,repeatPreflightAgeRejects;
      double maxRepeatPreflightMs;
      // 0.6.62 measured fresh pair sample->Submit median 45.866 ms.
      // Consumer adapts only from accepted NEW pairs outside restarts.
      const int PredictionInitialMs=46,PredictionMinMs=33,PredictionMaxMs=60;
      volatile int predictionMs=PredictionInitialMs;
      double predictionEstimateMs=PredictionInitialMs;
      int predictionUpdates,predictionSamples,predictionMinObserved=PredictionInitialMs,predictionMaxObserved=PredictionInitialMs;
      double predictionAbsTimingErrorSum;
      double maxRenderQueryMs,maxWaitGetPosesMs,maxSystemPoseCallMs;
      volatile bool ready,ending,done,displayComplete,cleanupConfirmed;
      volatile string failure;
      int accepted,fresh,repeated,published;int freshLR,freshRL;double maxAge,maxPoseAge,maxUpload,maxMove,maxAngle,displaySeconds;
      public double[][] OpticalCoefficients {get;private set;}
      public double RenderHalfIpdMeters {get;private set;}
      public string OpticsCalibration {get;private set;}
      int opticsRechecks;double maxOpticsCheckMs;
      int trialAccepted,trialFresh,trialLR,trialRL;double trialSeconds,confirmWaitSeconds;
      int preparationSkipped,trialSkipped,ageRejected,alignmentRejected,recoveryEpisodes,recoveredEpisodes;
      const double YawNoSubmitLimitMs=150;
      // At 150 ms, clear the currently submitted imagery and enter a short
      // fail-closed restart, not an unbounded retry of old frames.
      const double RestartDeadlineMs=1000,RestartTotalLimitMs=8000;
      const int RestartLimit=12,RestartFreshNeeded=3,RestartClearLimit=2;
      bool restarting,restartHasSubmit;
      long restartOutageStamp,restartPauseStamp;
      int restartCount,restartCompleted,restartClears,restartEpisodeClears,restartFloorPair,restartFresh,restartLR,restartRL;
      double restartTotalMs,restartPausedMs,restartMaxOutageMs;
      bool autoStarted;
      readonly bool walk,extendedWalk,recoverWalk,retryWaitWalk;
      // Consumer-only opportunity from an already successful WaitGetPoses,
      // in which neither eye has been submitted. No new call is made while
      // waiting briefly for a distinct, current-pose-eligible native pair.
      const double RetryTicketLimitMs=45;
      float[] retryCompositorPose;long retryPoseStamp;int retryFloorPair;
      int retryOpens,retryTooLate,retryWaitLoops,retryDirectChecks,retryPreflightHolds,retryAttempts,retryMeasured,retryLate,retryExpired,retryCancelled;
      double retryMaxCloseAgeMs,retryMaxAttemptAgeMs;volatile bool walkInputEnabled;volatile int walkInputEpoch;
      // Only a normally accepted, measured two-eye Submit publishes this
      // proof. Restart / late / unmeasured submits cannot release a pause.
      sealed class WalkSubmitProof {
        public readonly int Epoch,FreshPair;public readonly long Stamp;
        public WalkSubmitProof(int epoch,int freshPair,long stamp){Epoch=epoch;FreshPair=freshPair;Stamp=stamp;}
      }
      volatile WalkSubmitProof walkSubmitProof;
      double autoStartWaitSeconds,lastDiagnosticMs=-1000;
      readonly uint selfPid=(uint)Process.GetCurrentProcess().Id;
      readonly List<string> transportRows=new List<string>();
      int transportProbeErrors;
      string lastSkipReason="none";
      int lastSubmitPair;
      const double AutoRendererWaitSeconds=5;
      double maxPoseCallMs;int slowPoseCalls;
      int sourceRejected,cueRequests,cueBeepsCompleted,cueErrors;
      int temporalMismatchInitial,temporalMismatchPreSubmit,temporalMismatchSubmitted;
      Thread cueTail;
      double maxSourceAngle,maxSourceMove;
      int previousVisualMask=-1;
      long sourceDiagnosticEpoch;
      readonly List<string> sourceRows=new List<string>();
      long lastAcceptedStamp,skipStartedStamp;
      double maxSubmitGapMs,maxRejectedPoseAgeMs,maxRejectedPairAgeMs,maxRejectedAngle,maxRejectedMove;
      public bool DisplayComplete {get{return displayComplete;}}
      public bool FreeYaw {get{return yaw!=null;}}
      int TrialLimitSeconds {get{return extendedWalk?LiveVisualGate.WalkExtendedTrialSeconds:walk?LiveVisualGate.WalkTrialSeconds:yaw!=null?LiveVisualGate.YawTrialSeconds:LiveVisualGate.TrialSeconds;}}
      bool TrialExpired(Stopwatch trial){
        return trial!=null&&!restarting&&trial.Elapsed.TotalSeconds>=TrialLimitSeconds;
      }
      bool YawAllowed(Stopwatch trial){
        return yaw!=null&&trial!=null&&!restarting;
      }
      public bool TransportVerified {get{return displayComplete&&done&&cleanupConfirmed&&failure==null&&fresh>=20&&freshLR>0&&freshRL>0&&(yaw!=null?(autoStarted&&trialFresh>=20&&trialLR>0&&trialRL>0):(visualGate==null||(visualGate.Confirmed&&trialFresh>=20&&trialLR>0&&trialRL>0)));}}
      public bool CompletedSuccessfully {get{return TransportVerified;}}
      public bool Cleaned {get{return done&&cleanupConfirmed;}}
      public LiveFirstPersonStream(int pid,string stamp,bool optimize=false,bool precise=false,bool slowYaw=false,bool walk=false,bool extendedWalk=false,bool recoverWalk=false,bool retryWaitWalk=false){if((walk&&!slowYaw)||(extendedWalk&&!walk)||(recoverWalk&&!extendedWalk)||(retryWaitWalk&&!recoverWalk))throw new ArgumentException("Walk requires verified yaw transport.");this.walk=walk;this.extendedWalk=extendedWalk;this.recoverWalk=recoverWalk;this.retryWaitWalk=retryWaitWalk;gameId=pid;tag=stamp;optimized=optimize;preciseConsumer=precise;yaw=slowYaw?new LiveYawProof():null;visualGate=precise&&!slowYaw?new LiveVisualGate():null;}
      static double Age(long timestamp){return (Stopwatch.GetTimestamp()-timestamp)*1000.0/Stopwatch.Frequency;}
      public void Start(){
        worker=new Thread(Run);worker.IsBackground=true;worker.Start();Stopwatch wait=Stopwatch.StartNew();
        while(!ready&&!done&&!stop&&wait.Elapsed.TotalSeconds<25){if(!GameFocus(gameId)||StopKey()){stop=true;break;}Thread.Sleep(10);}
        if(!ready||done||stop)throw new InvalidOperationException("Live VR preparation failed: "+(failure??"cancelled, lost focus, or timed out"));
      }
      // Producer only, fenced against consumer runtime shutdown. An invalid
      // sample stops walking; losing input cannot masquerade as stick neutral.
      void EnableWalkInput(){if(walk){walkInputEpoch++;if(recoverWalk)walkSubmitProof=null;walkInputEnabled=true;}}
      void DisableWalkInput(){if(walk){walkInputEnabled=false;if(recoverWalk)walkSubmitProof=null;}}
      void RecordWalkSubmit(int pair,bool isNew){
        if(!recoverWalk||!walkInputEnabled)return;
        WalkSubmitProof prior=walkSubmitProof;
        int freshPair=isNew?pair:prior!=null&&prior.Epoch==walkInputEpoch?prior.FreshPair:0;
        // The entire stamp + latest distinct pair + generation is read atomically
        // via an immutable object. No producer lock is taken by the consumer.
        walkSubmitProof=new WalkSubmitProof(walkInputEpoch,freshPair,Interlocked.Read(ref lastAcceptedStamp));
      }
      bool WalkProofActive(int epoch,WalkSubmitProof proof){
        return recoverWalk&&walkInputEnabled&&ready&&!ending&&!done&&!stop&&!displayComplete&&
          epoch==walkInputEpoch&&proof!=null&&proof.Epoch==epoch&&proof.FreshPair>0&&proof.Stamp!=0;
      }
      WalkInput SampleRecoverWalkInputLocked(){
        int epoch=walkInputEpoch;WalkSubmitProof before=walkSubmitProof;
        if(!WalkProofActive(epoch,before)||renderRuntime==null)return WalkInput.Blocked("transport_inactive_or_no_fresh_pair",epoch);
        double beforeAge=Age(before.Stamp);
        if(beforeAge<0||beforeAge>YawNoSubmitLimitMs)return WalkInput.Blocked("transport_hard_gap",epoch);
        // Even while temporarily paused, read actual controller state. A
        // disconnected device / unavailable input must never retain arming.
        WalkInput input=renderRuntime.ReadLeftStick();input.Epoch=epoch;
        WalkSubmitProof after=walkSubmitProof;
        if(!WalkProofActive(epoch,after))return WalkInput.Blocked("transport_generation_changed",walkInputEpoch);
        double afterAge=Age(after.Stamp);
        if(afterAge<0||afterAge>YawNoSubmitLimitMs)return WalkInput.Blocked("transport_hard_gap",epoch);
        input.SubmitAgeMs=Math.Max(beforeAge,afterAge);
        input.FreshPair=after.FreshPair;
        if(input.Valid&&(beforeAge>100||afterAge>100)){
          input.SoftTransportHold=true;
          // If proof arrived during the input query, hold this sample anyway.
          // Require a strictly newer distinct accepted pair than the stale proof.
          input.FreshPair=afterAge>100?after.FreshPair:before.FreshPair;
          input.Reason="transport_soft_hold";
        }
        return input;
      }
      bool WalkInputFresh(){
        long stamp=Interlocked.Read(ref lastAcceptedStamp);
        return walk&&walkInputEnabled&&ready&&!ending&&!done&&!stop&&!displayComplete&&stamp!=0&&Age(stamp)<=100;
      }
      public WalkInput SampleWalkInput(){
        lock(renderPoseGate){
          if(recoverWalk)return SampleRecoverWalkInputLocked();
          int epoch=walkInputEpoch;
          if(!WalkInputFresh()||renderRuntime==null)return WalkInput.Blocked("transport_not_ready",epoch);
          WalkInput input=renderRuntime.ReadLeftStick();input.Epoch=epoch;
          if(!WalkInputFresh()||epoch!=walkInputEpoch)return WalkInput.Blocked("transport_changed",walkInputEpoch);
          return input;
        }
      }
      public LivePoseSnapshot LatestPose(bool predict=false){
        if(yaw==null){lock(gate){return !ready||ending||done||latestPose==null||Age(latestPose.Stamp)>80?null:latestPose;}}
        // The native producer asks IVRSystem for a fresh pose immediately before
        // arming a pair, independently of a blocking compositor call. Rendering
        // is not permission to submit; all consumer eligibility checks remain.
        lock(renderPoseGate){
          if(!ready||ending||done||stop||renderRuntime==null)return null;
          int horizon=predict?predictionMs:0;
          long start=Stopwatch.GetTimestamp();float[] pose=renderRuntime.RenderDirectPose(horizon);double age=Age(start);
          maxRenderQueryMs=Math.Max(maxRenderQueryMs,age);
          if(age>80){directRenderExpired++;lock(gate){latestPose=null;}return null;}
          double move,angle;PreviewRuntime.Motion(renderDirectAnchor,pose,out move,out angle);
          if(!Fin(move)||!Fin(angle))
            throw new InvalidDataException("Invalid producer direct pose; no native arm.");
          if(ending||done||stop)return null;
          LivePoseSnapshot snapshot=new LivePoseSnapshot(pose,start,horizon);directRenderSamples++;if(horizon>0)predictionSamples++;
          lock(gate){latestPose=snapshot;}return snapshot;
        }
      }
      // Adapt horizon, never the pose attached to an already rendered frame.
      // A missed/old/repeated/recovery pair cannot train the estimator.
      void LearnPrediction(LivePoseSnapshot used,double sampleToSubmitMs){
        if(used.PredictionMs<=0||!Fin(sampleToSubmitMs)||sampleToSubmitMs<0||sampleToSubmitMs>100)return;
        predictionAbsTimingErrorSum+=Math.Abs(sampleToSubmitMs-used.PredictionMs);
        double bounded=Math.Max(PredictionMinMs,Math.Min(PredictionMaxMs,sampleToSubmitMs));
        predictionEstimateMs=.9*predictionEstimateMs+.1*bounded;
        int next=(int)Math.Round(predictionEstimateMs);
        predictionMs=next;predictionUpdates++;
        predictionMinObserved=Math.Min(predictionMinObserved,next);predictionMaxObserved=Math.Max(predictionMaxObserved,next);
      }
      public bool ConsumerEnded {get{return ending||done;}}
      public string PoseMailboxStatus(){
        lock(gate){return "ready="+ready+" ending="+ending+" done="+done+" pose_age_ms="+(latestPose==null?"none":N(Age(latestPose.Stamp)))+" max_pose_age_ms=80";}
      }
      public bool Publish(EyeBitmap leftImage,EyeBitmap rightImage,LivePoseSnapshot pose,int pair){
        if(pose==null||pose.Matrix.Length!=12||leftImage==null||rightImage==null||leftImage.W!=1280||rightImage.W!=1280||leftImage.H!=720||rightImage.H!=720)throw new InvalidDataException("Live mailbox geometry/pose missing.");
        lock(gate){if(ending||done||displayComplete||stop)return false;published++;latestFrame=new LiveFirstPersonFrame{Left=leftImage,Right=rightImage,Pose=pose,Pair=pair,Completed=Stopwatch.GetTimestamp()};return true;}
      }
      LiveFirstPersonFrame LatestFrame(){lock(gate){return latestFrame;}}
      public bool Finish(){ending=true;return worker==null||worker.Join(5000);}
      public string Describe(){return "display_s="+N(displaySeconds)+" published="+published+" accepted="+accepted+" fresh="+fresh+" repeated="+repeated+" fresh_LR="+freshLR+" fresh_RL="+freshRL+" max_pair_age_ms="+N(maxAge)+" max_render_pose_age_ms="+N(maxPoseAge)+" max_upload_ms="+N(maxUpload)+" max_move_m="+N(maxMove)+" max_angle_deg="+N(maxAngle)+" duration_complete="+displayComplete+" cleanup="+Cleaned+" error="+(failure??"none")+(preciseConsumer?" optics_calibration="+(OpticsCalibration??"none")+" render_ipd_m="+N(RenderHalfIpdMeters*2)+" optics_rechecks="+opticsRechecks+" max_optics_check_ms="+N(maxOpticsCheckMs):"")+(yaw==null?"":yaw.Describe())+(visualGate==null?"":" visual_confirmed="+visualGate.Confirmed+" confirm_wait_s="+N(confirmWaitSeconds)+" trial_s="+N(trialSeconds)+" trial_accepted="+trialAccepted+" trial_fresh="+trialFresh+" trial_LR="+trialLR+" trial_RL="+trialRL)+(yaw==null?"":" transport_verified="+TransportVerified+" auto_started="+autoStarted+" auto_start_wait_s="+N(autoStartWaitSeconds)+" transport_probe_rows="+transportRows.Count+" transport_probe_errors="+transportProbeErrors+" trial_s="+N(trialSeconds)+" trial_accepted="+trialAccepted+" trial_fresh="+trialFresh+" trial_LR="+trialLR+" trial_RL="+trialRL+" trial_target_s="+TrialLimitSeconds+" motion_verified="+yaw.Verified+" preparation_skipped="+preparationSkipped+" trial_skipped="+trialSkipped+" age_rejected="+ageRejected+" alignment_rejected="+alignmentRejected+" recovery_episodes="+recoveryEpisodes+" recovered_episodes="+recoveredEpisodes+" max_submit_gap_ms="+N(maxSubmitGapMs)+" max_rejected_pose_age_ms="+N(maxRejectedPoseAgeMs)+" max_rejected_pair_age_ms="+N(maxRejectedPairAgeMs)+" max_rejected_delta_deg="+N(maxRejectedAngle)+" max_rejected_delta_m="+N(maxRejectedMove)+" no_submit_limit_ms="+N(YawNoSubmitLimitMs)+" max_pose_call_ms="+N(maxPoseCallMs)+" slow_pose_calls="+slowPoseCalls+" source_rejected="+sourceRejected+" temporal_mismatch_initial="+temporalMismatchInitial+" temporal_mismatch_pre_submit="+temporalMismatchPreSubmit+" temporal_mismatch_submitted="+temporalMismatchSubmitted+" max_source_delta_deg="+N(maxSourceAngle)+" max_source_delta_m="+N(maxSourceMove)+" cue_requests="+cueRequests+" cue_beeps_completed="+cueBeepsCompleted+" cue_errors="+cueErrors+" source_diagnostic_rows="+sourceRows.Count+" prediction_initial_ms="+PredictionInitialMs+" prediction_next_ms="+predictionMs+" prediction_min_ms="+predictionMinObserved+" prediction_max_ms="+predictionMaxObserved+" prediction_samples="+predictionSamples+" prediction_updates="+predictionUpdates+" prediction_mean_abs_timing_error_ms="+N(predictionUpdates==0?0:predictionAbsTimingErrorSum/predictionUpdates)+" producer_direct_samples="+directRenderSamples+" producer_direct_expired="+directRenderExpired+" max_producer_direct_query_ms="+N(maxRenderQueryMs)+" pre_wait_fresh_holds="+preWaitFreshHolds+" repeat_preflight_lookahead_ms="+RepeatLookaheadMs+" repeat_preflight_checks="+repeatPreflightChecks+" repeat_preflight_held_pairs="+repeatPreflightHolds+" repeat_preflight_waits="+repeatPreflightWaits+" repeat_preflight_current_rejects="+repeatPreflightCurrentRejects+" repeat_preflight_forecast_rejects="+repeatPreflightForecastRejects+" repeat_preflight_age_rejects="+repeatPreflightAgeRejects+" max_repeat_preflight_ms="+N(maxRepeatPreflightMs)+" max_wait_get_poses_ms="+N(maxWaitGetPosesMs)+" max_pose_system_call_ms="+N(maxSystemPoseCallMs)+" restart_count="+restartCount+" restart_completed="+restartCompleted+" restart_clears="+restartClears+" restart_total_ms="+N(restartTotalMs)+" restart_paused_ms="+N(restartPausedMs)+" restart_max_outage_ms="+N(restartMaxOutageMs)+" restart_incomplete="+restarting+" restart_deadline_ms="+N(RestartDeadlineMs)+" restart_limit="+RestartLimit); }
      void CheckDesktop(){if(stop||ending||!GameFocus(gameId)||StopKey())throw new OperationCanceledException("Live preview stopped or game focus lost.");}
      bool TrackingGuard(float[] reference,float[] systemReference,float[] pose,float[] direct,bool yawActive,string phase,string sample,double poseCallMs,double elapsedSincePoseMs,out double sourceMove,out double sourceAngle){
        double move,angle,systemMove,systemAngle;
        PreviewRuntime.Motion(reference,pose,out move,out angle);PreviewRuntime.Motion(systemReference,direct,out systemMove,out systemAngle);PreviewRuntime.Motion(pose,direct,out sourceMove,out sourceAngle);
        maxMove=Math.Max(maxMove,Math.Max(move,systemMove));maxAngle=Math.Max(maxAngle,Math.Max(angle,systemAngle));
        // Free pose applies only to the moving diagnostic; still mode unchanged.
        double moveLimit=.025;
        bool absoluteValid=Fin(move)&&Fin(systemMove)&&Fin(angle)&&Fin(systemAngle)
          &&(yaw!=null||(move<=moveLimit&&systemMove<=moveLimit&&angle<=3&&systemAngle<=3));
        bool sourceFinite=Fin(sourceMove)&&Fin(sourceAngle);
        bool sourcesAgree=sourceFinite&&sourceMove<=.02&&sourceAngle<=2;
        if(yaw!=null){
          if(sourceFinite){maxSourceMove=Math.Max(maxSourceMove,sourceMove);maxSourceAngle=Math.Max(maxSourceAngle,sourceAngle);}
          sourceRows.Add(N(Age(sourceDiagnosticEpoch)) + ","+phase+","+sample+","+N(poseCallMs)+","+N(elapsedSincePoseMs)+","+N(move)+","+N(angle)+","+N(systemMove)+","+N(systemAngle)+","+N(sourceMove)+","+N(sourceAngle)+","+(absoluteValid?1:0)+","+(sourcesAgree?1:0));
        }
        // WaitGetPoses returns a render-time pose; IVRSystem with prediction=0
        // returns a current-time pose. They need not be equal during motion.
        // For this diagnostic, the direct pose still must match the immutable
        // candidate before Submit (YawFrameReady and CheckRendered). Both
        // sources must be valid; still-mode constraints are unchanged.
        if(!absoluteValid||!sourceFinite||(yaw==null&&!sourcesAgree))throw new OperationCanceledException("Tracking invalid; phase="+phase+" allowed="+(yaw==null?N(moveLimit)+"m/3deg":"unrestricted valid pose")+" compositor="+N(move)+"m/"+N(angle)+"deg direct="+N(systemMove)+"m/"+N(systemAngle)+"deg source_difference="+N(sourceMove)+"m/"+N(sourceAngle)+"deg.");
        if(yaw!=null&&!sourcesAgree){
          if(sample=="initial")temporalMismatchInitial++;else temporalMismatchPreSubmit++;
          // Record the difference, do not reject a valid current-time frame
          // because the compositor predicted a different pose.
        }
        if(yaw!=null&&yaw.HasNeutral)yaw.CheckTrackingRange(pose,direct);
        return true;
      }
      bool SampleConfirm(LiveVisualGate input,StreamWriter log,string stage,ref int previousMask){
        bool ctrl=Down(0x11),f11=Down(0x7A);
        bool acceptedNow=input.Sample(ctrl,f11);
        int mask=(ctrl?1:0)|(f11?2:0);
        if(yaw!=null&&(mask!=previousMask||acceptedNow)){
          Note(log,"YAW INPUT phase="+stage+" ctrl="+ctrl+" f11="+f11+" "+input.DescribeInput());
          previousMask=mask;
        }
        return acceptedNow;
      }
      void SkipSourceSample(StreamWriter log,Stopwatch trial,bool yawActive,float[] pose,float[] direct,double move,double angle,string sample){
        sourceRejected++;lastSkipReason="source_"+sample;
        if(trial==null)preparationSkipped++;else trialSkipped++;
        // Retained for fail-closed eligibility paths; the temporal difference
        // alone is no longer a rejection in the moving diagnostic.
        yaw.ObserveRejected(pose,direct,yawActive);
        if(restarting)ResetRestartProof();
        if(skipStartedStamp==0){
          skipStartedStamp=Stopwatch.GetTimestamp();recoveryEpisodes++;
          Note(log,"YAW SOURCE SKIP phase="+Phase(trial,yawActive)+" sample="+sample+" source_difference="+N(move)+"m/"+N(angle)+"deg | no Submit; independent producer continues sampling");
        }
      }
      string Phase(Stopwatch trial,bool yawActive){
        return restarting?"RESTART_SYNC":trial==null?(yaw==null?"WAIT_VISIBLE":"WAIT_COMPOSITOR"):yaw==null?"TRIAL_STILL":(walk?"TRIAL_WALK_":"TRIAL_YAW_")+TrialLimitSeconds.ToString(Inv);
      }
      // Age and render/direct alignment are per-pair eligibility checks, not
      // reasons to end the entire session on a single late frame. Never resubmit
      // a rejected pair or substitute a new pose for its captured geometry.
      static bool YawFrameReady(LiveFirstPersonFrame frame,float[] direct,out double age,out double poseAge,out double move,out double angle){
        PreviewRuntime.Motion(frame.Pose.Matrix,direct,out move,out angle);
        age=Age(frame.Completed);poseAge=Age(frame.Pose.Stamp);
        return Fin(age)&&Fin(poseAge)&&age>=0&&poseAge>=0&&age<=80&&poseAge<=100&&Fin(move)&&Fin(angle)&&move<=.015&&angle<=2;
      }
      // Pure eligibility check before WaitGetPoses. A preflight miss does not
      // replace/retime any texture, grant a Submit, or change restart proof.
      bool HoldRepeatedBeforeWait(PreviewRuntime vr,StreamWriter log,LiveFirstPersonFrame frame,Stopwatch trial){
        if(frame.Pair==repeatPreflightPair){repeatPreflightWaits++;return true;}
        repeatPreflightChecks++;
        long started=Stopwatch.GetTimestamp();
        double age=Age(frame.Completed),poseAge=Age(frame.Pose.Stamp);
        double move=0,angle=0,futureMove=0,futureAngle=0;
        string reason=null;
        if(!Fin(age)||!Fin(poseAge)||age<0||poseAge<0||age+RepeatLookaheadMs>80||poseAge+RepeatLookaheadMs>100){
          reason="age";repeatPreflightAgeRejects++;
        }else{
          float[] direct=vr.DirectPose();
          if(!YawFrameReady(frame,direct,out age,out poseAge,out move,out angle)){
            reason="current";repeatPreflightCurrentRejects++;
          }else{
            float[] future=vr.DirectPose(RepeatLookaheadMs);
            PreviewRuntime.Motion(frame.Pose.Matrix,future,out futureMove,out futureAngle);
            if(!Fin(futureMove)||!Fin(futureAngle)||futureMove>.015||futureAngle>2){
              reason="forecast";repeatPreflightForecastRejects++;
            }
          }
        }
        maxRepeatPreflightMs=Math.Max(maxRepeatPreflightMs,Age(started));
        if(reason==null)return false;
        // Hold only this already-displayed pair; the next pair is evaluated
        // normally. The regular 150ms gap watchdog remains active.
        repeatPreflightPair=frame.Pair;repeatPreflightHolds++;repeatPreflightWaits++;
        lastSkipReason="repeat_preflight_"+reason;
        Note(log,"REPEAT PREFLIGHT HOLD pair="+frame.Pair+" reason="+reason+" trial_s="+N(trial.Elapsed.TotalSeconds)+" age_ms="+N(age)+" pose_age_ms="+N(poseAge)+" current="+N(move)+"m/"+N(angle)+"deg forecast="+N(futureMove)+"m/"+N(futureAngle)+"deg | no WaitGetPoses; next pair eligible normally");
        RecordTransport(vr,"repeat_preflight_"+reason,trial);
        return true;
      }
      // Experimental 0.6.76 path. The stored compositor pose is only the
      // tracking/timing reference of the outstanding wait. The actual texture
      // pose is ALWAYS that of the newly verified native pair, and every
      // existing zero-prediction alignment, age, optics and restart guard
      // remains mandatory. Never retain a ticket after either-eye Submit.
      void OpenRetryTicket(StreamWriter log,LiveFirstPersonFrame rejected,Stopwatch trial,float[] compositorPose,long poseStamp){
        if(!retryWaitWalk||trial==null||restarting||stop||ending||displayComplete)return;
        if(retryCompositorPose!=null){
          // Another candidate failed in the same opportunity. Never extend time.
          retryFloorPair=Math.Max(retryFloorPair,rejected.Pair);return;
        }
        double age=Age(poseStamp);
        if(!Fin(age)||age<0||age>RetryTicketLimitMs||lastAcceptedStamp==0||Age(lastAcceptedStamp)>YawNoSubmitLimitMs){
          retryTooLate++;return;
        }
        retryCompositorPose=(float[])compositorPose.Clone();retryPoseStamp=poseStamp;retryFloorPair=rejected.Pair;retryOpens++;
        Note(log,"WALK RETRY OPEN rejected_pair="+retryFloorPair+" wait_age_ms="+N(age)+" submit_gap_ms="+N(Age(lastAcceptedStamp))+" limit_ms="+N(RetryTicketLimitMs));
      }
      void CloseRetryTicket(StreamWriter log,string reason){
        if(retryCompositorPose==null)return;
        double age=Age(retryPoseStamp);retryMaxCloseAgeMs=Math.Max(retryMaxCloseAgeMs,age);
        if(reason=="expired")retryExpired++;else if(reason!="submit_attempt")retryCancelled++;
        Note(log,"WALK RETRY CLOSE reason="+reason+" floor_pair="+retryFloorPair+" wait_age_ms="+N(age));
        retryCompositorPose=null;retryPoseStamp=0;retryFloorPair=0;
      }
      bool RetryTicketAlive(StreamWriter log){
        if(retryCompositorPose==null)return false;
        if(restarting||stop||ending||done||displayComplete){CloseRetryTicket(log,"inactive");return false;}
        double age=Age(retryPoseStamp);
        if(!Fin(age)||age<0||age>RetryTicketLimitMs){CloseRetryTicket(log,"expired");return false;}
        return true;
      }
      string RetryTicketSummary(){
        return "opens="+retryOpens+" too_late="+retryTooLate+" wait_loops="+retryWaitLoops+" direct_checks="+retryDirectChecks+" preflight_holds="+retryPreflightHolds+" submit_attempts="+retryAttempts+" measured_success="+retryMeasured+" late_submit="+retryLate+" expired="+retryExpired+" cancelled="+retryCancelled+" max_close_age_ms="+N(retryMaxCloseAgeMs)+" max_attempt_age_ms="+N(retryMaxAttemptAgeMs)+" limit_ms="+N(RetryTicketLimitMs);
      }
      void ResetRestartProof(){restartFresh=restartLR=restartRL=0;}
      void CheckRestartDeadline(){
        double outage=Age(restartOutageStamp);
        restartMaxOutageMs=Math.Max(restartMaxOutageMs,outage);
        if(outage>=RestartDeadlineMs||restartTotalMs+outage>=RestartTotalLimitMs)
          throw new TimeoutException("Yaw transport restart deadline; outage_ms="+N(outage)+" budget_ms="+N(RestartDeadlineMs)+" total_ms="+N(restartTotalMs+outage)+".");
      }
      void ClearRestartOutput(PreviewRuntime vr,StreamWriter log,Stopwatch trial){
        CheckDesktop();CheckRestartDeadline();
        if(restartEpisodeClears>=RestartClearLimit)throw new TimeoutException("Yaw restart repeated output loss; clear limit reached.");
        vr.ClearForRecovery();
        restartClears++;restartEpisodeClears++;
        // Take the floor AFTER clear; a pair already in the mailbox is not a
        // new recovery pair. Keep texture ownership until usual cleanup.
        LiveFirstPersonFrame old=LatestFrame();
        if(old!=null)restartFloorPair=Math.Max(restartFloorPair,old.Pair);
        restartHasSubmit=false;ResetRestartProof();
        Note(log,"YAW RESTART CLEAR episode="+restartCount+" clear="+restartEpisodeClears+" floor_pair="+restartFloorPair+" | old image removed, waiting for fresh pairs");
        RecordTransport(vr,restartEpisodeClears==1?"restart_begin_clear":"restart_reclear",trial);CheckRestartDeadline();
      }
      void BeginRestart(PreviewRuntime vr,StreamWriter log,Stopwatch trial,long outageStamp){
        if(restartCount>=RestartLimit){RecordTransport(vr,"restart_limit",trial);throw new TimeoutException("Yaw transport restart count limit reached.");}
        CloseRetryTicket(log,"restart");DisableWalkInput();restartCount++;restarting=true;restartOutageStamp=outageStamp;restartPauseStamp=Stopwatch.GetTimestamp();restartEpisodeClears=0;
        restartFloorPair=0;ResetRestartProof();yaw.ResetCenterHold();
        if(trial!=null)trial.Stop();
        else if(visualGate!=null)visualGate.Rearm(true);
        double gap=Age(outageStamp);maxSubmitGapMs=Math.Max(maxSubmitGapMs,gap);
        Note(log,"YAW RESTART BEGIN episode="+restartCount+" outage_ms="+N(gap)+" trial_s="+(trial==null?"none":N(trial.Elapsed.TotalSeconds))+" | silent recovery; measurement clock paused");
        ClearRestartOutput(vr,log,trial);
      }
      // Called before another compositor wait and immediately before Submit.
      // true means this iteration must restart without sending its candidate.
      bool CheckYawRecovery(PreviewRuntime vr,StreamWriter log,Stopwatch trial){
        if(yaw==null||lastAcceptedStamp==0)return false;
        if(restarting){
          CheckRestartDeadline();
          if(restartHasSubmit&&Age(lastAcceptedStamp)>YawNoSubmitLimitMs){ClearRestartOutput(vr,log,trial);return true;}
          return false;
        }
        if(Age(lastAcceptedStamp)<=YawNoSubmitLimitMs)return false;
        BeginRestart(vr,log,trial,lastAcceptedStamp);return true;
      }
      void CompleteRestart(PreviewRuntime vr,StreamWriter log,Stopwatch trial){
        CheckDesktop();CheckRestartDeadline();
        double outage=Age(restartOutageStamp),paused=Age(restartPauseStamp);
        restartTotalMs+=outage;restartPausedMs+=paused;restartMaxOutageMs=Math.Max(restartMaxOutageMs,outage);
        restartCompleted++;restarting=false;
        if(trial!=null){trial.Start();EnableWalkInput();}
        Note(log,"YAW RESTART RESUMED episode="+restartCount+" outage_ms="+N(outage)+" paused_ms="+N(paused)+" fresh="+restartFresh+" LR="+restartLR+" RL="+restartRL+" trial_s="+(trial==null?"none":N(trial.Elapsed.TotalSeconds))+" | silent recovery complete");
        RecordTransport(vr,"restart_resume",trial);
      }
      void SkipYawFrame(PreviewRuntime vr,StreamWriter log,LiveFirstPersonFrame frame,Stopwatch trial,bool yawActive,float[] pose,float[] direct,double age,double poseAge,double move,double angle){
        lastSkipReason="pair_age_or_alignment";
        if(trial==null)preparationSkipped++;else trialSkipped++;
        rejectedRenderPair=frame.Pair;
        if(!Fin(age)||!Fin(poseAge)||age<0||poseAge<0||age>80||poseAge>100)ageRejected++;
        if(!Fin(move)||!Fin(angle)||move>.015||angle>2)alignmentRejected++;
        if(Fin(age))maxRejectedPairAgeMs=Math.Max(maxRejectedPairAgeMs,age);
        if(Fin(poseAge))maxRejectedPoseAgeMs=Math.Max(maxRejectedPoseAgeMs,poseAge);
        if(Fin(angle))maxRejectedAngle=Math.Max(maxRejectedAngle,angle);
        if(Fin(move))maxRejectedMove=Math.Max(maxRejectedMove,move);
        yaw.ObserveRejected(pose,direct,yawActive);
        if(restarting)ResetRestartProof();
        if(skipStartedStamp==0){
          skipStartedStamp=Stopwatch.GetTimestamp();recoveryEpisodes++;
          RecordTransport(vr,"pair_reject",trial);
          Note(log,"YAW FRAME SKIP phase="+Phase(trial,yawActive)+" pair="+frame.Pair+" pose_age_ms="+N(poseAge)+" pair_age_ms="+N(age)+" delta="+N(move)+"m/"+N(angle)+"deg prediction_ms="+frame.Pose.PredictionMs+" target_error_ms="+N(poseAge-frame.Pose.PredictionMs)+" | no Submit; waiting for fresh aligned pair");
        }
      }
      // A returned successful two-eye Submit is still counted as transport.
      // False marks an unmeasured restart frame even on the final restart pair.
      bool YawSubmitSucceeded(PreviewRuntime vr,StreamWriter log,Stopwatch trial,int pair,bool isNew){
        if(yaw==null)return true;
        long previous=lastAcceptedStamp;
        double gap=previous==0?0:Age(previous);
        maxSubmitGapMs=Math.Max(maxSubmitGapMs,gap);
        Interlocked.Exchange(ref lastAcceptedStamp,Stopwatch.GetTimestamp());
        if(skipStartedStamp!=0){
          recoveredEpisodes++;
          Note(log,"YAW FRAME RECOVERED pair="+pair+" recovery_ms="+N(Age(skipStartedStamp))+" max_submit_gap_ms="+N(maxSubmitGapMs));
          skipStartedStamp=0;
        }
        // A successful Submit can itself return late. Start recovery rather
        // than count it as measured motion; do not resubmit it after clear.
        if(!restarting&&gap>YawNoSubmitLimitMs){BeginRestart(vr,log,trial,previous);return false;}
        if(!restarting)return true;
        CheckRestartDeadline();
        if(pair<=restartFloorPair)throw new InvalidOperationException("Restart submitted a pre-clear pair.");
        // If a recovery Submit itself stalled, discard any proof accumulated
        // before that stall and require three new fresh distinct pairs again.
        if(restartHasSubmit&&gap>YawNoSubmitLimitMs){ClearRestartOutput(vr,log,trial);return false;}
        restartHasSubmit=true;
        if(isNew){restartFresh++;if((pair&1)==1)restartLR++;else restartRL++;}
        if(restartFresh>=RestartFreshNeeded&&restartLR>0&&restartRL>0)CompleteRestart(vr,log,trial);
        return false;
      }
      static void DiscardPending(ref LiveFirstPersonTextures pending){
        if(pending!=null){pending.Dispose();pending=null;}
      }
      // This timer is owned by the consumer thread only; never share the producer's handle.
      static double ConsumerWait(LivePrecisePollTimer timer){
        long start=Stopwatch.GetTimestamp();if(timer!=null)timer.WaitOnce();else Thread.Sleep(1);
        return (Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency;
      }
      void RecordTransport(PreviewRuntime vr,string reason,Stopwatch trial){
        if(yaw==null)return;
        LiveFirstPersonFrame frame=LatestFrame();
        double now=Age(sourceDiagnosticEpoch);
        try{
          string local=N(now)+","+reason+","+restartCount+","+(trial==null?"":N(trial.Elapsed.TotalSeconds))+","+
            (lastAcceptedStamp==0?"":N(Age(lastAcceptedStamp)))+","+lastSubmitPair+","+(frame==null?0:frame.Pair)+","+
            (frame==null?"":N(Age(frame.Completed)))+","+(frame==null?"":N(Age(frame.Pose.Stamp)))+","+lastSkipReason+","+
            N(vr.LastCompositorWaitMs)+","+N(vr.LastPoseSystemMs);
          transportRows.Add(local+","+vr.TransportSnapshot());
          lastDiagnosticMs=now;
        }catch(Exception){transportProbeErrors++;}
      }
      // Never block the pose/texture pipeline for an audio cue.
      void SignalAsync(int frequency,int count=1){
        if(yaw!=null)Interlocked.Increment(ref cueRequests);
        // The single automatic start cue must not block presentation.
        Thread previous=yaw!=null?cueTail:null;
        Thread cue=new Thread(delegate(){try{if(previous!=null)previous.Join();for(int j=0;j<count&&!stop&&!ending;j++){if(j>0)Thread.Sleep(70);if(!stop&&!ending){Console.Beep(frequency,110);if(yaw!=null)Interlocked.Increment(ref cueBeepsCompleted);}}}catch{if(yaw!=null)Interlocked.Increment(ref cueErrors);}});
        cue.IsBackground=true;cue.Start();if(yaw!=null)cueTail=cue;
      }
      void Run(){
        StreamWriter log=null,csv=null;PreviewRuntime vr=null;PreviewD3D d3d=null;LivePrecisePollTimer consumerTimer=null;var retained=new Queue<LiveFirstPersonTextures>();LiveFirstPersonTextures current=null,pendingTexture=null;LiveFirstPersonFrame shown=null;
        Stopwatch display=null,trial=null;bool clean=true;
        try{
          log=yaw!=null?(StreamWriter)new LiveTraceWriter("VPVR_FIRST_PERSON_LIVE_"+tag+".txt"):new StreamWriter("VPVR_FIRST_PERSON_LIVE_"+tag+".txt");log.AutoFlush=yaw==null;
          csv=yaw!=null?(StreamWriter)new LiveTraceWriter("VPVR_FIRST_PERSON_LIVE_"+tag+".csv"):new StreamWriter("VPVR_FIRST_PERSON_LIVE_"+tag+".csv");csv.AutoFlush=yaw==null;csv.WriteLine("seconds,submit,pair,new_pair,completion_age_ms,pose_age_ms,upload_ms,pose_call_ms,submit_pair_ms,previous_consumer_wait_ms,consumer_precise"+(yaw==null?"":",yaw_window,render_yaw_deg,render_pose_delta_deg,render_pose_delta_m")+(yaw!=null?",visual_confirmed,trial_seconds,phase":visualGate==null?"":",visual_confirmed,trial_seconds,phase")+(yaw==null?"":",extension_confirmed,extension_started,render_pitch_deg,render_roll_deg,restart_frame,restart_episode,auto_started,source_initial_delta_deg,source_initial_delta_m,source_pre_submit_delta_deg,source_pre_submit_delta_m,render_prediction_ms,actual_sample_to_submit_ms,prediction_timing_error_ms,prediction_next_ms"));
          Note(log,retryWaitWalk?"VPVR 0.6.76 WALK COMPOSITOR RETRY | bounded 45ms opportunity after rejected pair; no extra WaitGetPoses during retry, strict final guards untouched.":recoverWalk?"VPVR 0.6.75 WALK SHORT-PAUSE RECOVERY | 60s automatic start | same scope, speed and transport; measured fresh pair required for soft resume.":extendedWalk?"VPVR 0.6.74 EXTENDED LEFT STICK | 60s automatic start | same verified transport, seated, neutral stick before motion.":walk?"VPVR 0.6.73 LEFT STICK | 30s automatic start | same verified transport, seated, neutral stick before motion.":yaw!=null?"VPVR 0.6.70 BUFFERED TRACE REPEAT PREFLIGHT | 120s automatic start | 46ms adaptive render prediction unchanged. For already-submitted pairs only, check current and 10ms lookahead before opening WaitGetPoses; on miss hold that pair until new one. Fresh pair, actual zero-prediction final alignment/age, exact rendered pose and 12 silent bounded restarts unchanged.":(preciseConsumer?"VPVR 0.6.47 PRECISE CONSUMER | dual calibrated optics; second Ctrl+F11 confirms visible garden before 5s still trial; local 2ms timer; unchanged pose/texture guards. ":optimized?"VPVR 0.6.40 FAST | 0.6.38 optimizations; reusable CPU RGBA scratch; immutable new textures. ":"VPVR 0.6.37 baseline | ")+"first-person LIVE 5-second transport proof. Stay seated and still; stop immediately if uncomfortable. No game-memory access on this thread.");
          CheckDesktop();
          if(preciseConsumer){
            consumerTimer=new LivePrecisePollTimer();var probe=new List<double>();
            for(int k=0;k<3;k++)probe.Add(ConsumerWait(consumerTimer));
            Note(log,"CONSUMER TIMER ready=True requested_ms="+LivePrecisePollTimer.TargetMs+" startup_wait_median_ms="+N(BenchMedian(probe)));
          }
          vr=new PreviewRuntime(log,preciseConsumer?new Action(CheckDesktop):null,yaw!=null);d3d=new PreviewD3D(log);
          float[] directAnchor;float[] anchor=vr.Stabilize(log,out directAnchor);
          if(anchor==null||stop||ending)throw new OperationCanceledException("No stable seated pose.");
          CheckDesktop();vr.VerifyOpticsUnchanged();OpticalCoefficients=vr.OpticalCoefficients;RenderHalfIpdMeters=vr.RenderHalfIpdMeters;OpticsCalibration=vr.OpticsCalibration;
          if(yaw!=null){lock(renderPoseGate){renderRuntime=vr;renderDirectAnchor=(float[])directAnchor.Clone();}
            Note(log,"RENDER POSE SOURCE IVRSystem seated predicted per native pair | initial 46ms, adaptive 33..60ms; neutral stays current-time (0ms). WaitGetPoses/Submit consumer-owned; final exact-render/current agreement unchanged.");
          }else lock(gate){latestPose=new LivePoseSnapshot(anchor,Stopwatch.GetTimestamp());}
          ready=true;
          Stopwatch startup=Stopwatch.StartNew();sourceDiagnosticEpoch=Stopwatch.GetTimestamp();int lastPair=0;double previousWaitMs=0;
          while(!stop&&!ending&&accepted<(extendedWalk?LiveVisualGate.WalkExtendedSubmitCap:walk?LiveVisualGate.WalkSubmitCap:yaw!=null?LiveVisualGate.YawSubmitCap:visualGate==null?600:LiveVisualGate.SubmitCap)){
            CheckDesktop();if(CheckYawRecovery(vr,log,trial)){previousWaitMs=ConsumerWait(consumerTimer);continue;}if(TrialExpired(trial)){displayComplete=true;break;}
            if(display==null&&startup.Elapsed.TotalSeconds>=25)throw new TimeoutException("No verified first-person frame arrived in time.");
            if(yaw!=null&&display!=null&&trial==null&&!restarting&&display.Elapsed.TotalSeconds>=AutoRendererWaitSeconds+restartPausedMs/1000)throw new TimeoutException("Compositor did not identify this process as last frame renderer; automatic trial not started.");
            if(yaw!=null&&display!=null&&display.Elapsed.TotalSeconds>=AutoRendererWaitSeconds+TrialLimitSeconds+1+RestartTotalLimitMs/1000)throw new TimeoutException("Total live display deadline reached.");
            if(visualGate!=null&&display!=null){
              if(!visualGate.Confirmed&&!restarting){
                if(display.Elapsed.TotalSeconds>=LiveVisualGate.WaitSeconds+(yaw==null?0:restartPausedMs/1000))throw new TimeoutException("Visible image not confirmed with second Ctrl+F11; no measured trial started.");
                if(SampleConfirm(visualGate,log,"WAIT_VISIBLE",ref previousVisualMask)){confirmWaitSeconds=display.Elapsed.TotalSeconds;Note(log,"LIVE USER VISUAL CONFIRMED after_s="+N(confirmWaitSeconds)+(yaw==null?" | hold comfortable forward pose until high movement signal":" | 120s trial starts on the next verified Submit; no start cue"));}
              }
              if(display.Elapsed.TotalSeconds>=LiveVisualGate.WaitSeconds+TrialLimitSeconds+1+(yaw==null?0:RestartTotalLimitMs/1000))throw new TimeoutException("Total live display deadline reached.");
            }
            // Do not repeatedly enter a blocking compositor wait while the only
            // available pair is missing, rejected or already too old. Producer
            // samples independently; wait briefly for a distinct fresh pair.
            bool retryActive=retryWaitWalk&&RetryTicketAlive(log);
            LiveFirstPersonFrame retryCandidate=null;
            if(yaw!=null){
              LiveFirstPersonFrame nextFrame=LatestFrame();
              if(nextFrame==null||nextFrame.Pair==rejectedRenderPair||(restarting&&nextFrame.Pair<=restartFloorPair)||Age(nextFrame.Completed)>80||Age(nextFrame.Pose.Stamp)>100){
                preWaitFreshHolds++;if(retryActive)retryWaitLoops++;previousWaitMs=ConsumerWait(consumerTimer);continue;
              }
              if(retryActive){
                if(nextFrame.Pair<=retryFloorPair||nextFrame.Pair<=lastPair){retryWaitLoops++;previousWaitMs=ConsumerWait(consumerTimer);continue;}
                // Pin a distinct immutable candidate for this attempt; a newer
                // mailbox publication never substitutes for the pinned proof.
                retryCandidate=nextFrame;
              }else if(trial!=null&&!restarting&&nextFrame.Pair==lastPair&&HoldRepeatedBeforeWait(vr,log,nextFrame,trial)){
                previousWaitMs=ConsumerWait(consumerTimer);continue;
              }
            }
            bool retryUsed=retryCandidate!=null;double retrySubmitAge=0;int retrySubmitFloor=0;
            long poseCallStart=Stopwatch.GetTimestamp(),poseReturnStamp;
            float[] direct,pose;double poseCallMs;
            if(retryUsed){
              if(!RetryTicketAlive(log)){previousWaitMs=ConsumerWait(consumerTimer);continue;}
              pose=retryCompositorPose;poseReturnStamp=retryPoseStamp;
              direct=vr.DirectPose();poseCallMs=Age(poseCallStart);retryDirectChecks++;
              if(!RetryTicketAlive(log)){previousWaitMs=ConsumerWait(consumerTimer);continue;}
              double ca,pa,dm,da;
              if(!YawFrameReady(retryCandidate,direct,out ca,out pa,out dm,out da)){
                // A predicted newer pair might become aligned in a few ms.
                // No upload, no Submit and no extra WaitGetPoses for this poll.
                retryPreflightHolds++;retryWaitLoops++;previousWaitMs=ConsumerWait(consumerTimer);continue;
              }
            }else{
              pose=vr.Pose(out direct);long actualPoseReturn=Stopwatch.GetTimestamp();poseCallMs=(actualPoseReturn-poseCallStart)*1000.0/Stopwatch.Frequency;
              if(yaw!=null){maxPoseCallMs=Math.Max(maxPoseCallMs,poseCallMs);maxWaitGetPosesMs=Math.Max(maxWaitGetPosesMs,vr.LastCompositorWaitMs);maxSystemPoseCallMs=Math.Max(maxSystemPoseCallMs,vr.LastPoseSystemMs);if(poseCallMs>35){slowPoseCalls++;RecordTransport(vr,"slow_wait",trial);Note(log,"YAW SLOW POSE CALL ms="+N(poseCallMs)+" wait_get_poses_ms="+N(vr.LastCompositorWaitMs)+" system_pose_ms="+N(vr.LastPoseSystemMs)+" last_submit_gap_ms="+(lastAcceptedStamp==0?"none":N(Age(lastAcceptedStamp))));}}
              poseReturnStamp=retryWaitWalk?actualPoseReturn:Stopwatch.GetTimestamp();
            }
            bool yawActive=YawAllowed(trial);
            double sourceMove,sourceAngle;
            if(!TrackingGuard(anchor,directAnchor,pose,direct,yawActive,Phase(trial,yawActive),"initial",poseCallMs,retryUsed?Age(poseReturnStamp):0,out sourceMove,out sourceAngle)){
              if(retryUsed)CloseRetryTicket(log,"source_initial");SkipSourceSample(log,trial,yawActive,pose,direct,sourceMove,sourceAngle,"initial");RecordTransport(vr,"source_initial",trial);previousWaitMs=ConsumerWait(consumerTimer);continue;
            }
            double initialSourceMove=sourceMove,initialSourceAngle=sourceAngle;
            if(yaw==null)lock(gate){latestPose=new LivePoseSnapshot(pose,Stopwatch.GetTimestamp());}
            if(CheckYawRecovery(vr,log,trial)){previousWaitMs=ConsumerWait(consumerTimer);continue;}
            LiveFirstPersonFrame frame=retryUsed?retryCandidate:LatestFrame();if(frame==null||(restarting&&frame.Pair<=restartFloorPair)){previousWaitMs=ConsumerWait(consumerTimer);continue;}
            double age=0,poseAge=0,renderDeltaM=0,renderDeltaDeg=0;
            if(yaw!=null&&!YawFrameReady(frame,direct,out age,out poseAge,out renderDeltaM,out renderDeltaDeg)){
              SkipYawFrame(vr,log,frame,trial,yawActive,pose,direct,age,poseAge,renderDeltaM,renderDeltaDeg);OpenRetryTicket(log,frame,trial,pose,poseReturnStamp);previousWaitMs=ConsumerWait(consumerTimer);continue;
            }
            bool isNew=frame.Pair!=lastPair;double uploadMs=0;
            if(isNew){
              if(yaw==null&&(Age(frame.Completed)>150||Age(frame.Pose.Stamp)>220))throw new TimeoutException("Verified pair stale before texture creation.");
              Stopwatch upload=Stopwatch.StartNew();pendingTexture=new LiveFirstPersonTextures(d3d,frame,optimized);uploadMs=upload.Elapsed.TotalMilliseconds;maxUpload=Math.Max(maxUpload,uploadMs);
            }
            // Keep the last accepted pair and its textures alive independently of a
            // candidate that may fail the post-upload eligibility check.
            LiveFirstPersonFrame candidate=isNew?frame:shown;
            LiveFirstPersonTextures candidateTexture=isNew?pendingTexture:current;
            if(candidateTexture==null||candidate==null){DiscardPending(ref pendingTexture);previousWaitMs=ConsumerWait(consumerTimer);continue;}
            CheckDesktop();
            if(preciseConsumer){long opticsStart=Stopwatch.GetTimestamp();vr.VerifyOpticsUnchanged();opticsRechecks=vr.OpticsRechecks;maxOpticsCheckMs=Math.Max(maxOpticsCheckMs,Age(opticsStart));}
            float[] nowDirect=vr.DirectPose();yawActive=YawAllowed(trial);
            if(!TrackingGuard(anchor,directAnchor,pose,nowDirect,yawActive,Phase(trial,yawActive),"pre_submit",poseCallMs,Age(poseReturnStamp),out sourceMove,out sourceAngle)){
              DiscardPending(ref pendingTexture);if(retryUsed)CloseRetryTicket(log,"source_pre_submit");SkipSourceSample(log,trial,yawActive,pose,nowDirect,sourceMove,sourceAngle,"pre_submit");RecordTransport(vr,"source_pre_submit",trial);previousWaitMs=ConsumerWait(consumerTimer);continue;
            }
            if(yaw!=null&&!YawFrameReady(candidate,nowDirect,out age,out poseAge,out renderDeltaM,out renderDeltaDeg)){
              DiscardPending(ref pendingTexture);SkipYawFrame(vr,log,candidate,trial,yawActive,pose,nowDirect,age,poseAge,renderDeltaM,renderDeltaDeg);OpenRetryTicket(log,candidate,trial,pose,poseReturnStamp);
              previousWaitMs=ConsumerWait(consumerTimer);continue;
            }
            if(yaw==null){
              age=Age(candidate.Completed);poseAge=Age(candidate.Pose.Stamp);
              if(age>150||poseAge>220)throw new TimeoutException("Live pair stale: completed="+N(age)+"ms pose="+N(poseAge)+"ms; no more submissions.");
            }
            if(CheckYawRecovery(vr,log,trial)){DiscardPending(ref pendingTexture);previousWaitMs=ConsumerWait(consumerTimer);continue;}
            if(TrialExpired(trial)){displayComplete=true;break;}
            if(visualGate!=null&&display!=null&&!visualGate.Confirmed&&!restarting&&display.Elapsed.TotalSeconds>=LiveVisualGate.WaitSeconds+(yaw==null?0:restartPausedMs/1000))throw new TimeoutException("Visible image confirmation deadline reached before Submit.");
            double renderYaw=0;
            if(yaw!=null&&trial!=null){
              // The exact same immutable candidate and sampled direct pose passed
              // YawFrameReady above; angular/pose scope proof remains a hard guard.
              yaw.CheckRendered(candidate.Pose.Matrix,nowDirect,out renderDeltaM,out renderDeltaDeg);
              renderYaw=yaw.CheckSubmission(candidate.Pose.Matrix,yawActive);
            }
            // Last age check immediately before Submit, including on repeated pairs.
            if(yaw!=null&&!YawFrameReady(candidate,nowDirect,out age,out poseAge,out renderDeltaM,out renderDeltaDeg)){
              DiscardPending(ref pendingTexture);SkipYawFrame(vr,log,candidate,trial,yawActive,pose,nowDirect,age,poseAge,renderDeltaM,renderDeltaDeg);OpenRetryTicket(log,candidate,trial,pose,poseReturnStamp);
              previousWaitMs=ConsumerWait(consumerTimer);continue;
            }
            if(CheckYawRecovery(vr,log,trial)){DiscardPending(ref pendingTexture);previousWaitMs=ConsumerWait(consumerTimer);continue;}
            if(restarting&&candidate.Pair<=restartFloorPair)throw new InvalidOperationException("Restart candidate predates clear.");
            if(retryUsed){
              // Re-check the actual opportunity age after upload and all
              // proof work. Expiry is not a rejection of the candidate itself.
              if(!RetryTicketAlive(log)||!isNew||candidate.Pair<=retryFloorPair||candidate.Pair<=lastPair){
                CloseRetryTicket(log,"candidate_or_deadline");DiscardPending(ref pendingTexture);previousWaitMs=ConsumerWait(consumerTimer);continue;
              }
              double ticketAge=Age(retryPoseStamp);
              if(!Fin(ticketAge)||ticketAge<0||ticketAge>RetryTicketLimitMs){
                CloseRetryTicket(log,"expired");DiscardPending(ref pendingTexture);previousWaitMs=ConsumerWait(consumerTimer);continue;
              }
              // Consume opportunity BEFORE the first eye, even if Submit
              // fails. No logging or additional OpenVR work in this last gate.
              retrySubmitAge=ticketAge;retrySubmitFloor=retryFloorPair;
              retryAttempts++;retryMaxAttemptAgeMs=Math.Max(retryMaxAttemptAgeMs,ticketAge);
              retryMaxCloseAgeMs=Math.Max(retryMaxCloseAgeMs,ticketAge);
              retryCompositorPose=null;retryPoseStamp=0;retryFloorPair=0;
            }
            // Supply the exact pose sampled for this immutable pair, never the latest pose.
            // Transfer texture ownership before Submit in case only one eye succeeds.
            if(pendingTexture!=null){retained.Enqueue(pendingTexture);pendingTexture=null;}
            current=candidateTexture;shown=candidate;
            long submitStart=Stopwatch.GetTimestamp();
            double actualSampleToSubmitMs=(submitStart-shown.Pose.Stamp)*1000.0/Stopwatch.Frequency;
            vr.SubmitPair(current.Left,current.Right,shown.Pose.Matrix);double submitMs=Age(submitStart);
            if(yaw!=null&&(initialSourceMove>.02||initialSourceAngle>2||sourceMove>.02||sourceAngle>2))temporalMismatchSubmitted++;
            lastSubmitPair=shown.Pair;bool measured=YawSubmitSucceeded(vr,log,trial,shown.Pair,isNew);
            if(retryUsed){
              if(measured)retryMeasured++;else retryLate++;
              Note(log,"WALK RETRY SUBMIT RETURN pair="+shown.Pair+" floor_pair="+retrySubmitFloor+" wait_age_ms="+N(retrySubmitAge)+" delta_deg="+N(renderDeltaDeg)+" delta_m="+N(renderDeltaM)+" measured="+measured+" submit_ms="+N(submitMs));
            }
            if(display==null)display=Stopwatch.StartNew();accepted++;
            if(measured&&trial==null){
              if(yaw!=null){
                // Submit success is not a physical display acknowledgement.
                // Wait for the compositor to identify this process as renderer,
                // then start on a verified fresh-enough accepted pair.
                if(vr.LastRenderer()==selfPid){
                  yaw.MarkTrialNeutral(shown.Pose.Matrix,pose,nowDirect);yaw.WindowOpened=true;
                  autoStarted=true;autoStartWaitSeconds=display.Elapsed.TotalSeconds;
                  trial=Stopwatch.StartNew();SignalAsync(1200);EnableWalkInput();
                  Note(log,"LIVE AUTO START | own compositor renderer pid="+selfPid+" | CUE 1200Hz x1 | "+TrialLimitSeconds+"s trial; no user confirmation; no fixed pose amplitude caps");
                  RecordTransport(vr,"auto_start",trial);
                }
              }else if(visualGate==null||visualGate.Confirmed){
                trial=visualGate==null?display:Stopwatch.StartNew();
                if(visualGate!=null){Note(log,"LIVE TRIAL START | 5s still from first Submit after user confirmation; hold still");SignalAsync(1200);}
              }
            }
            if(measured&&trial!=null){
              RecordWalkSubmit(shown.Pair,isNew);
              if(yaw!=null&&isNew)LearnPrediction(shown.Pose,actualSampleToSubmitMs);
              trialAccepted++;if(isNew){trialFresh++;if((shown.Pair&1)==1)trialLR++;else trialRL++;}
              if(yaw!=null)yaw.ObserveAccepted(shown.Pose.Matrix,yawActive,isNew,renderYaw,renderDeltaM,renderDeltaDeg,trial.Elapsed.TotalSeconds);
            }
            if(yaw!=null&&Age(sourceDiagnosticEpoch)-lastDiagnosticMs>=1000)RecordTransport(vr,"periodic",trial);
            if(isNew){fresh++;if((shown.Pair&1)==1)freshLR++;else freshRL++;lastPair=shown.Pair;while(retained.Count>6)retained.Dequeue().Dispose();}else repeated++;
            maxAge=Math.Max(maxAge,age);maxPoseAge=Math.Max(maxPoseAge,poseAge);
            // Build each optional CSV section separately; keep header order.
            string csvRow=N(display.Elapsed.TotalSeconds)+","+accepted+","+shown.Pair+","+(isNew?1:0)+","+N(age)+","+N(poseAge)+","+N(uploadMs)+","+N(poseCallMs)+","+N(submitMs)+","+N(previousWaitMs)+","+(preciseConsumer?1:0);
            if(yaw!=null)csvRow+=","+(yawActive?1:0)+","+N(renderYaw)+","+N(renderDeltaDeg)+","+N(renderDeltaM);
            if(visualGate!=null||yaw!=null)csvRow+=","+(visualGate!=null&&visualGate.Confirmed?1:0)+","+(trial==null?"":N(trial.Elapsed.TotalSeconds))+","+(measured?Phase(trial,yawActive):"RESTART_SYNC");
            // Legacy extension columns remain zero for report compatibility.
            if(yaw!=null)csvRow+=",0,0,"+N(yaw.LastSubmittedPitch)+","+N(yaw.LastSubmittedRoll)+","+(measured?0:1)+","+restartCount+","+(autoStarted?1:0)+","+N(initialSourceAngle)+","+N(initialSourceMove)+","+N(sourceAngle)+","+N(sourceMove)+","+shown.Pose.PredictionMs+","+N(actualSampleToSubmitMs)+","+N(actualSampleToSubmitMs-shown.Pose.PredictionMs)+","+predictionMs;
            csv.WriteLine(csvRow);
            if(accepted==1)Note(log,"FIRST LIVE FIRST-PERSON STEREO accepted by compositor | pair="+shown.Pair+(yaw!=null?" | waiting for own renderer; no input needed":visualGate==null?" (actual display needs user confirmation)":" | WAIT_VISIBLE for up to 15s; confirm actual garden with second Ctrl+F11, then wait for high signal."));
            previousWaitMs=ConsumerWait(consumerTimer);
          }
        }catch(Exception e){if(yaw!=null){if(trial!=null)trial.Stop();if(display!=null)display.Stop();}failure=e.GetType().Name+": "+e.Message;if(log!=null)Note(log,"LIVE STOP: "+failure);if(!ending)stop=true;if(!(e is OperationCanceledException)&&yaw!=null&&vr!=null&&sourceDiagnosticEpoch!=0)RecordTransport(vr,"stop",trial);}
        finally{
          DisableWalkInput();
          if(retryWaitWalk&&log!=null){CloseRetryTicket(log,"session_end");Note(log,"WALK RETRY SUMMARY "+RetryTicketSummary());}
          if(display!=null){display.Stop();displaySeconds=display.Elapsed.TotalSeconds;}
          if(trial!=null){trial.Stop();trialSeconds=trial.Elapsed.TotalSeconds;}
          if(restarting){double outage=Age(restartOutageStamp);restartMaxOutageMs=Math.Max(restartMaxOutageMs,outage);restartTotalMs+=outage;restartPausedMs+=Age(restartPauseStamp);if(log!=null)Note(log,"YAW RESTART INCOMPLETE episode="+restartCount+" outage_ms="+N(outage));}
          // Fence producer reads before clearing/shutting down the runtime.
          // No native query can use the interface or buffer after this lock.
          lock(renderPoseGate){renderRuntime=null;}
          // Clear compositor before releasing immutable texture references.
          if(vr!=null)try{vr.Dispose();clean=vr.CleanupConfirmed;}catch{clean=false;}
          if(pendingTexture!=null)try{pendingTexture.Dispose();}catch{clean=false;}
          while(retained.Count>0)try{retained.Dequeue().Dispose();}catch{clean=false;}
          if(d3d!=null)try{d3d.Dispose();}catch{clean=false;}
          if(consumerTimer!=null)try{consumerTimer.Dispose();if(log!=null)Note(log,"CONSUMER TIMER closed=True");}catch(Exception e){clean=false;if(log!=null)Note(log,"CONSUMER TIMER cleanup failed: "+e.Message);}
          if(csv!=null)try{csv.Dispose();if(csv is LiveTraceWriter&&log!=null)Note(log,"LIVE CSV IO SUMMARY "+((LiveTraceWriter)csv).Describe());}catch(Exception e){if(yaw!=null&&failure==null)failure="Live CSV close failed: "+e.Message;}
          if(yaw!=null)try{
            using(var diagnostic=new StreamWriter("VPVR_FIRST_PERSON_TRANSPORT_"+tag+".csv")){
              diagnostic.WriteLine("ms_since_ready,event,restart_episode,trial_seconds,submit_gap_ms,last_submit_pair,mailbox_pair,mailbox_age_ms,mailbox_pose_age_ms,last_skip_reason,last_wait_ms,last_system_ms,"+PreviewRuntime.TransportFields);
              foreach(string row in transportRows)diagnostic.WriteLine(row);
            }
          }catch(Exception e){if(failure==null)failure="Transport diagnostics save failed: "+e.Message;}
          if(yaw!=null)try{
            using(var diagnostic=new StreamWriter("VPVR_FIRST_PERSON_SOURCE_SYNC_"+tag+".csv")){
              diagnostic.WriteLine("ms_since_ready,phase,sample,pose_call_ms,elapsed_since_pose_ms,compositor_move_m,compositor_angle_deg,direct_move_m,direct_angle_deg,source_difference_m,source_difference_deg,absolute_valid,sources_agree");
              foreach(string row in sourceRows)diagnostic.WriteLine(row);
            }
          }catch(Exception e){if(failure==null)failure="Source diagnostics save failed: "+e.Message;}
          cleanupConfirmed=clean;done=true;
          if(log!=null)try{if(log is LiveTraceWriter)Note(log,"LIVE TRACE IO SUMMARY "+((LiveTraceWriter)log).Describe());Note(log,"LIVE CONSUMER FINAL "+Describe());log.Dispose();}catch{}
        }
      }
    }
    public static void RunGardenFirstPersonLiveProof(){RunPlacementDynamic(null,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonFastProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonPreciseProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonStockTimerProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonPipelineTimerProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonYawProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonWalkProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonWalkExtendedProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonWalkRecoveryProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true,true,true,true,true,true);}
    public static void RunGardenFirstPersonWalkCompositorRetryProof(){RunPlacementDynamic(null,true,true,true,true,true,true,true,true,true,true,true,true,true,true,true);}
  }
}
