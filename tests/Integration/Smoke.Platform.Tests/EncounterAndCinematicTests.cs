using Smoke.Camera;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Persistence;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class EncounterAndCinematicTests
{
    [Fact]
    public void EncounterHandlesDelayedAndConditionedWavesPartialBudgetFailuresStaleHandlesCancelAndMidWaveCheckpoint()
    {
        var def = new EncounterDefinition(
            encounterId: 10,
            waves:
            [
                new EncounterWaveDefinition(WaveId: 1, TotalToSpawn: 3, MaxConcurrentActive: 2, DelayMicroseconds: 100_000),
                new EncounterWaveDefinition(WaveId: 2, TotalToSpawn: 0, MaxConcurrentActive: 0), // empty wave!
                new EncounterWaveDefinition(WaveId: 3, TotalToSpawn: 2, MaxConcurrentActive: 2, DelayMicroseconds: 0, RequiredConditionId: 7)
            ],
            ownerTag: 55);

        var director = new EncounterDirector(def, maxSlots: 16);
        var active = new List<EncounterParticipantHandle>();
        var wavesStarted = new List<int>();
        int completions = 0;

        // Idle encounter does zero work and zero allocations.
        EncounterSpawnCallback idleSpawn = static (_, _, _) => true;
        director.Step(16_666, idleSpawn);
        long beforeIdle = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            director.Step(16_666, idleSpawn);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - beforeIdle);

        Assert.True(director.TryStart());

        // Still within 100ms delay -> nothing spawns.
        director.Step(50_000, (_, _, h) => { active.Add(h); return true; }, onWaveStarted: w => wavesStarted.Add(w));
        Assert.Empty(active);

        // Inject transient spawn failure on first attempt after delay, then allow spawn.
        bool allowSpawn = false;
        director.Step(60_000, (_, _, h) => { if (!allowSpawn) return false; active.Add(h); return true; }, onWaveStarted: w => wavesStarted.Add(w));
        Assert.Empty(active);
        allowSpawn = true;

        // Spawns up to MaxConcurrentActive = 2 (partial budget of 3 total).
        director.Step(16_666, (_, _, h) => { active.Add(h); return true; }, onWaveStarted: w => wavesStarted.Add(w));
        Assert.Equal(2, active.Count);
        Assert.Equal(2, director.ActiveParticipantCount);

        // Duplicate exit for same handle is ignored.
        var firstHandle = active[0];
        Assert.True(director.NotifyParticipantExited(firstHandle));
        Assert.False(director.NotifyParticipantExited(firstHandle));
        active.RemoveAt(0);

        // Next tick spawns the 3rd participant.
        director.Step(16_666, (_, _, h) => { active.Add(h); return true; });
        Assert.Equal(2, active.Count);
        Assert.Equal(3, director.SpawnedInCurrentWave);

        // Complete wave 1 -> skips empty wave 2 -> waits at wave 3 for condition 7.
        var staleWave1Handle = active[0];
        foreach (var h in active.ToArray())
            Assert.True(director.NotifyParticipantExited(h));
        active.Clear();

        bool cond7 = false;
        director.Step(16_666, (_, _, h) => { active.Add(h); return true; }, id => id == 7 && cond7, w => wavesStarted.Add(w));
        Assert.Equal(2, director.CurrentWaveIndex); // Wave 3 (index 2)
        Assert.Empty(active); // Condition 7 not yet met.

        // Stale wave-1 handle cannot affect wave 3!
        Assert.False(director.NotifyParticipantExited(staleWave1Handle));

        // Satisfy condition 7 -> wave 3 spawns 2 participants.
        cond7 = true;
        director.Step(16_666, (_, _, h) => { active.Add(h); return true; }, id => id == 7 && cond7, w => wavesStarted.Add(w));
        Assert.Equal(2, active.Count);

        // Defeat 1 of 2 in wave 3, then CAPTURE CHECKPOINT mid-wave!
        Assert.True(director.NotifyParticipantExited(active[0]));
        active.RemoveAt(0);
        Assert.Equal(1, director.ActiveParticipantCount);

        var catalog = new StageCatalog([new StageDefinition("arena", [new("entry", Vector3.Zero, Quaternion.Identity)])], []);
        var cp = new CheckpointCoordinator(catalog, "arena", "entry");
        cp.RegisterParticipant(director);
        byte[] saved = cp.CaptureBytes();

        // Finish encounter on original, then restore checkpoint mid-wave 3 into a fresh director!
        Assert.True(director.NotifyParticipantExited(active[0], _ => completions++));
        Assert.Equal(EncounterState.Completed, director.State);
        Assert.Equal(1, completions);

        var restoredDirector = new EncounterDirector(def, maxSlots: 16);
        var cp2 = new CheckpointCoordinator(catalog, "arena", "entry");
        cp2.RegisterParticipant(restoredDirector);
        cp2.RestoreBytes(saved);

        Assert.Equal(EncounterState.Running, restoredDirector.State);
        Assert.Equal(2, restoredDirector.CurrentWaveIndex);
        Assert.Equal(1, restoredDirector.ActiveParticipantCount);
        Assert.Equal(2, restoredDirector.SpawnedInCurrentWave);

        // Stepping restored director does NOT duplicate participants!
        int extraSpawns = 0;
        restoredDirector.Step(16_666, (_, _, _) => { extraSpawns++; return true; }, _ => true);
        Assert.Equal(0, extraSpawns);

        // Exiting the remaining restored handle completes cleanly once.
        Span<EncounterParticipantHandle> restoredHandles = stackalloc EncounterParticipantHandle[4];
        int restoredCount = restoredDirector.CopyActiveHandles(restoredHandles);
        Assert.Equal(1, restoredCount);
        int restoredCompletions = 0;
        Assert.True(restoredDirector.NotifyParticipantExited(restoredHandles[0], _ => restoredCompletions++));
        Assert.Equal(EncounterState.Completed, restoredDirector.State);
        Assert.Equal(1, restoredCompletions);

        // Cancel on same tick as last exit prevents completion and despawns cleanly.
        var cancelDir = new EncounterDirector(new EncounterDefinition(20, [new(1, 1, 1)], ownerTag: 99));
        cancelDir.TryStart();
        EncounterParticipantHandle hCancel = default;
        cancelDir.Step(16_666, (_, _, h) => { hCancel = h; return true; });
        int despawned = 0;
        Assert.True(cancelDir.CancelIfOwnerTagMatches(99, _ => despawned++));
        Assert.Equal(1, despawned);
        Assert.Equal(EncounterState.Cancelled, cancelDir.State);
        Assert.False(cancelDir.NotifyParticipantExited(hCancel));
    }

    [Fact]
    public void CinematicSequencerMatchesNormalAndSkipStatePreservesExternalInputLocksAndIsRateIndependent()
    {
        var seqDef = new CinematicSequenceDefinition(
            sequenceId: 1,
            durationMicroseconds: 1_000_000,
            cameraKeys:
            [
                new CinematicCameraKey(0, new(0, 2, 10), Vector3.Zero),
                new CinematicCameraKey(500_000, new(5, 3, 8), Vector3.Zero),
                new CinematicCameraKey(500_000, new(-5, 2, 8), Vector3.Zero, IsCut: true),
                new CinematicCameraKey(1_000_000, new(-5, 2, 4), Vector3.Zero)
            ],
            clipCues: [new CinematicClipCue(100_000, ClipId: 50, ActorId: 1)],
            audioCues: [new CinematicAudioCue(0, AudioCueId: 300)],
            subtitleCues: [new CinematicSubtitleCue(0, DurationMicroseconds: 400_000, SubtitleId: 400)],
            eventCues:
            [
                new CinematicEventCue(250_000, EventId: 10, Priority: 1, ApplyOnSkip: true),
                new CinematicEventCue(250_000, EventId: 20, Priority: 5, ApplyOnSkip: true), // higher priority at same timestamp -> fires FIRST!
                new CinematicEventCue(750_000, EventId: 30, Priority: 0, ApplyOnSkip: false), // temporary FX, skipped on Skip()
                new CinematicEventCue(900_000, EventId: 40, Priority: 0, ApplyOnSkip: true)
            ],
            ownerTag: 77);

        var initialCamera = new Camera3D(new(0, 1, 5), Vector3.Zero, Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);

        // 1. Normal playback at 30, 60, 120 Hz yields identical event order and restores camera & external input lock.
        string events30 = RunPlayback(seqDef, initialCamera, renderHz: 30, skipAtUs: -1, out var cam30, out bool externalLockHeld30, out var stoppedAudio30);
        string events60 = RunPlayback(seqDef, initialCamera, renderHz: 60, skipAtUs: -1, out var cam60, out bool externalLockHeld60, out _);
        string events120 = RunPlayback(seqDef, initialCamera, renderHz: 120, skipAtUs: -1, out var cam120, out bool externalLockHeld120, out _);

        Assert.Equal("20,10,30,40", events60); // Priority 5 (20) before Priority 1 (10) at t=250ms!
        Assert.Equal(events60, events30);
        Assert.Equal(events60, events120);
        Assert.Equal(initialCamera, cam30);
        Assert.Equal(initialCamera, cam60);
        Assert.Equal(initialCamera, cam120);
        Assert.True(externalLockHeld30 && externalLockHeld60 && externalLockHeld120);
        Assert.Contains(300, stoppedAudio30);

        // 2. Skip mid-playback at 300ms: already-fired 20,10 are NOT repeated; 30 (ApplyOnSkip=false) discarded; 40 applied once!
        string skippedEvents = RunPlayback(seqDef, initialCamera, renderHz: 60, skipAtUs: 300_000, out var camSkip, out bool externalLockHeldSkip, out var stoppedAudioSkip);
        Assert.Equal("20,10,40", skippedEvents);
        Assert.Equal(initialCamera, camSkip);
        Assert.True(externalLockHeldSkip);
        Assert.Contains(300, stoppedAudioSkip);

        // 3. Missing tracks (event-only cinematic) works cleanly headless and cancels on unload.
        var minimal = new CinematicSequenceDefinition(2, 500_000, ownerTag: 88);
        var locks = new InputLockCoordinator();
        var player = new CinematicSequencer(locks);
        player.Play(minimal, in initialCamera);
        Assert.True(locks.IsInputLocked);
        Assert.True(player.CancelIfOwnerTagMatches(88));
        Assert.Equal(CinematicPlaybackState.Cancelled, player.State);
        Assert.False(locks.IsInputLocked);

        static string RunPlayback(
            CinematicSequenceDefinition def,
            Camera3D initialCam,
            int renderHz,
            long skipAtUs,
            out Camera3D finalCamera,
            out bool externalLockStillHeld,
            out List<int> stoppedAudio)
        {
            var locks = new InputLockCoordinator();
            locks.AcquireLock(ownerId: 999); // External owner already holds an input lock!
            var player = new CinematicSequencer(locks);

            var currentCam = initialCam;
            var firedEvents = new List<int>();
            var stopped = new List<int>();
            var sinks = new CinematicSinks(
                ApplyCamera: c => currentCam = c,
                StopCinematicAudio: id => stopped.Add(id),
                DispatchEvent: id => firedEvents.Add(id));

            player.Play(def, in initialCam, in sinks);
            long stepUs = 1_000_000 / renderHz;
            long elapsed = 0;
            while (player.IsActive && elapsed < 2_000_000)
            {
                if (skipAtUs >= 0 && elapsed >= skipAtUs)
                {
                    player.Skip(in sinks);
                    break;
                }
                player.Step(stepUs, in sinks);
                elapsed += stepUs;
            }

            finalCamera = currentCam;
            externalLockStillHeld = locks.IsInputLocked && locks.HasLock(999) && locks.ActiveLockCount == 1;
            stoppedAudio = stopped;
            return string.Join(",", firedEvents);
        }
    }

    [Fact]
    public void CinematicSequencerSeekBackwardResetsCuesAndRestoresSpanningSubtitles()
    {
        var def = new CinematicSequenceDefinition(
            sequenceId: 7,
            durationMicroseconds: 1_000_000,
            cameraKeys:
            [
                new CinematicCameraKey(0, new(0, 1, 5), Vector3.Zero),
                new CinematicCameraKey(1_000_000, new(0, 1, 10), Vector3.Zero)
            ],
            clipCues: [new CinematicClipCue(300_000, ClipId: 1, ActorId: 2)],
            audioCues: [new CinematicAudioCue(600_000, AudioCueId: 99)],
            subtitleCues:
            [
                new CinematicSubtitleCue(100_000, DurationMicroseconds: 400_000, SubtitleId: 5),
                new CinematicSubtitleCue(650_000, DurationMicroseconds: 200_000, SubtitleId: 6)
            ],
            eventCues: [new CinematicEventCue(400_000, EventId: 42)]);

        var clips = new List<int>();
        var playedAudio = new List<int>();
        var stoppedAudio = new List<int>();
        var shownSubs = new List<int>();
        var clearedSubs = new List<int>();
        var events = new List<int>();
        var sinks = new CinematicSinks(
            PlayAuthoredClip: (c, _) => clips.Add(c),
            PlayCinematicAudio: id => playedAudio.Add(id),
            StopCinematicAudio: id => stoppedAudio.Add(id),
            ShowSubtitle: id => shownSubs.Add(id),
            ClearSubtitle: id => clearedSubs.Add(id),
            DispatchEvent: id => events.Add(id));

        var player = new CinematicSequencer();
        var cam = new Camera3D(new(0, 1, 5), Vector3.Zero, Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
        player.Play(def, in cam, in sinks);
        player.Step(800_000, in sinks);
        Assert.Single(clips);
        Assert.Single(playedAudio);
        Assert.Single(events);

        // Seek back into subtitle 5's active window [100ms, 500ms).
        shownSubs.Clear();
        clearedSubs.Clear();
        stoppedAudio.Clear();
        player.Seek(200_000, in sinks);

        Assert.Contains(99, stoppedAudio);
        Assert.Contains(6, clearedSubs);
        Assert.Equal([5], shownSubs);

        // Stepping forward again must re-fire clip 1, event 42, audio 99, and subtitle 6.
        player.Step(600_000, in sinks);
        Assert.Equal(2, clips.Count);
        Assert.Equal(2, events.Count);
        Assert.Equal(2, playedAudio.Count);
        Assert.Contains(6, shownSubs);
    }
}
