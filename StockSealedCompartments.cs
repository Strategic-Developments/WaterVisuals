using System;
using System.Collections.Generic;
using System.Threading;
using Jakaria.Components;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRageMath;
using DoorStatus = Sandbox.ModAPI.Ingame.DoorStatus;

namespace WaterVisuals
{
    // Sealed compartments for worlds running the stock Water Mod, which has no notion of them. The plugin builds the
    // enclosed cells of each grid near the camera whose hull crosses the waterline itself, with the same code the
    // SmartWater scripts use (SealedVolume.cs and PressurizationUtils.cs are compiled into the plugin), and feeds the GPU
    // mask exactly as the bridge does. Runs on the game's main thread from the draw hook; the flood fills run on workers.
    internal sealed class StockSealedCompartments : IDisposable
    {
        private const int QueryInterval = 10;
        private const int ReleaseFrames = 600;
        private const double QueryMargin = 300;
        private readonly Action<string> log;
        private readonly Dictionary<long, GridSealing> grids = new Dictionary<long, GridSealing>();
        private readonly List<MyEntity> found = new List<MyEntity>();
        private readonly List<MyCubeGrid> candidates = new List<MyCubeGrid>();
        private readonly List<KeyValuePair<double, GridSealing>> wanted = new List<KeyValuePair<double, GridSealing>>();
        private readonly List<long> released = new List<long>();
        private int frame;
        internal int Published, Tracked;

        internal StockSealedCompartments(Action<string> log) { this.log = log; }

        internal void Update(Vector3D camera, List<StockWaterBody> waters, float range, SealedMailbox mailbox)
        {
            frame++;
            if (frame % QueryInterval == 1) FindCandidates(camera, range);
            wanted.Clear();
            foreach (var cube in candidates)
            {
                if (cube.Closed || cube.MarkedForClose || !cube.InScene || cube.PositionComp == null) continue;
                BoundingSphereD sphere = cube.PositionComp.WorldVolume;
                double distance = Vector3D.Distance(camera, sphere.Center) - sphere.Radius;
                if (distance > range || !CrossesSurface(ref sphere, cube.GridSize, waters)) continue;
                GridSealing grid;
                if (!grids.TryGetValue(cube.EntityId, out grid) || grid.Grid != cube)
                {
                    if (grid != null) grid.Release();
                    grid = new GridSealing(cube, log);
                    grids[cube.EntityId] = grid;
                }
                grid.Request(frame);
                var volume = grid.Volume;
                if (volume != null && volume.SealedCount > 0) wanted.Add(new KeyValuePair<double, GridSealing>(distance, grid));
            }
            // The mailbox takes the nearest grids first when there are more than it carries
            wanted.Sort((a, b) => a.Key.CompareTo(b.Key));
            Published = 0;
            foreach (var pair in wanted)
            {
                var cube = pair.Value.Grid;
                var volume = pair.Value.Volume;
                if (mailbox.Add(cube.EntityId, cube.PositionComp.WorldMatrixNormalizedInv, volume.Min, volume.Size, cube.GridSize, volume.SealedBits))
                    Published++;
            }
            wanted.Clear();
            mailbox.Commit();
            if (frame % QueryInterval == 0) ReleaseUnused();
            Tracked = grids.Count;
        }

        private void FindCandidates(Vector3D camera, float range)
        {
            found.Clear();
            candidates.Clear();
            var sphere = new BoundingSphereD(camera, range + QueryMargin);
            MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, found);
            foreach (var entity in found)
            {
                var cube = entity as MyCubeGrid;
                if (cube == null || cube.IsPreview || cube.Physics == null || cube.BlocksCount == 0 || cube.MarkedForClose) continue;
                if (cube.Render != null && cube.Render.Transparency != 0) continue; // projections
                candidates.Add(cube);
            }
            found.Clear();
        }

        // Same test as the SmartWater scripts: the water whose planet box holds the grid, and the calm surface within
        // the grid's bounding sphere plus the highest wave, tide and two cells of margin
        private static bool CrossesSurface(ref BoundingSphereD sphere, float gridSize, List<StockWaterBody> waters)
        {
            foreach (var water in waters)
            {
                if (water.Planet == null || water.Planet.PositionComp == null) continue;
                if (water.Planet.PositionComp.WorldAABB.Contains(sphere.Center) != ContainmentType.Contains) continue;
                double depth = Vector3D.Distance(sphere.Center, water.Center) - water.Radius;
                return Math.Abs(depth) <= sphere.Radius + water.Slack + 2 * gridSize + 6;
            }
            return false;
        }

        private void ReleaseUnused()
        {
            released.Clear();
            foreach (var pair in grids)
            {
                var grid = pair.Value;
                if (grid.Grid.Closed || grid.Grid.MarkedForClose || frame - grid.WantedFrame > ReleaseFrames)
                {
                    grid.Release();
                    released.Add(pair.Key);
                }
            }
            foreach (long id in released) grids.Remove(id);
            released.Clear();
        }

        public void Dispose()
        {
            foreach (var grid in grids.Values) grid.Release();
            grids.Clear();
            candidates.Clear();
            Tracked = 0;
            Published = 0;
        }
    }

    // One grid's sealed volume: rebuilt on a worker when blocks, block integrity or door states change, coalesced to one
    // rebuild per second, at most two at once. A port of the SmartWater grid component's sealed-volume region.
    internal sealed class GridSealing
    {
        private const int JobMinInterval = 60;
        private const int MaxConcurrentJobs = 2;
        private const int DoorPollInterval = 15;
        private const int MaxLoggedErrors = 5;
        private static int loggedErrors;

        internal readonly MyCubeGrid Grid;
        private readonly IMyCubeGrid grid;
        private readonly Action<string> log;
        private SealedVolume volume;
        private SealedVolumeJob job;
        private bool jobRunning, dirty = true, subscribed, unsupported, released;
        private int lastJobFrame = int.MinValue / 2, nextDoorPoll;
        private long doorSignature, doorSignatureAtJobStart;
        private List<IMyDoor> doors;
        internal int WantedFrame;

        internal SealedVolume Volume { get { return volume; } }

        internal GridSealing(MyCubeGrid cube, Action<string> log)
        {
            Grid = cube;
            grid = cube;
            this.log = log;
        }

        internal void Request(int frame)
        {
            WantedFrame = frame;
            if (released) return;
            if (!subscribed)
            {
                subscribed = true;
                grid.OnBlockAdded += OnBlocksChanged;
                grid.OnBlockRemoved += OnBlocksChanged;
                grid.OnBlockIntegrityChanged += OnIntegrityChanged;
            }
            if (jobRunning)
            {
                if (job.Done) Reap(frame);
                return;
            }
            if (doors != null && doors.Count > 0 && frame >= nextDoorPoll)
            {
                nextDoorPoll = frame + DoorPollInterval;
                long signature = DoorSignature();
                if (signature != doorSignature) { doorSignature = signature; dirty = true; }
            }
            if (!dirty || unsupported) return;
            if (volume != null && frame - lastJobFrame < JobMinInterval) return;
            if (SealedVolumeJob.Running >= MaxConcurrentJobs) return;
            Start(frame);
        }

        internal void Release()
        {
            released = true;
            volume = null;
            doors = null;
            if (subscribed)
            {
                subscribed = false;
                grid.OnBlockAdded -= OnBlocksChanged;
                grid.OnBlockRemoved -= OnBlocksChanged;
                grid.OnBlockIntegrityChanged -= OnIntegrityChanged;
            }
            // A fill in flight finishes on its worker and is dropped
            if (jobRunning) job.Cancelled = true;
        }

        private void OnBlocksChanged(IMySlimBlock block) { dirty = true; unsupported = false; }
        private void OnIntegrityChanged(IMySlimBlock block) { dirty = true; }

        private void Start(int frame)
        {
            if (job == null) job = new SealedVolumeJob();
            job.Blocks.Clear();
            grid.GetBlocks(job.Blocks);
            job.GridMin = grid.Min;
            job.GridMax = grid.Max;
            job.GridSize = Grid.GridSize;
            job.Cancelled = false;
            job.Done = false;
            doorSignatureAtJobStart = doors != null ? DoorSignature() : 0;
            dirty = false;
            lastJobFrame = frame;
            Interlocked.Increment(ref SealedVolumeJob.Running);
            try
            {
                MyAPIGateway.Parallel.Start(job.Run);
                jobRunning = true;
            }
            catch (Exception exception)
            {
                Interlocked.Decrement(ref SealedVolumeJob.Running);
                dirty = true;
                Report("could not be started: " + exception.Message);
            }
        }

        private void Reap(int frame)
        {
            jobRunning = false;
            if (job.Cancelled) { dirty = true; return; }
            if (job.Error != null)
            {
                if (job.TooLarge) unsupported = true;
                else dirty = true;
                if (job.Error != "Cancelled") Report("not built: " + job.Error);
                return;
            }
            volume = job.Result;
            bool hadDoors = doors != null;
            if (doors == null) doors = new List<IMyDoor>(job.Doors.Count);
            doors.Clear();
            doors.AddRange(job.Doors);
            doorSignature = DoorSignature();
            nextDoorPoll = frame + DoorPollInterval;
            // A door that moved while the fill ran may or may not have been seen in its new state
            if (hadDoors && doorSignature != doorSignatureAtJobStart) dirty = true;
        }

        private long DoorSignature()
        {
            long signature = doors.Count;
            for (int i = 0; i < doors.Count; i++)
            {
                var door = doors[i];
                int state;
                if (door.Closed) state = 0;
                else
                {
                    var status = door.Status;
                    state = status == DoorStatus.Closed ? 1 : (status == DoorStatus.Closing ? 2 : 3);
                    if (door.IsFullyClosed) state += 4;
                }
                signature = unchecked(signature * 31 + state);
            }
            return signature;
        }

        private void Report(string message)
        {
            if (loggedErrors >= MaxLoggedErrors) return;
            loggedErrors++;
            log("sealed compartments of grid '" + Grid.DisplayName + "' (" + Grid.EntityId + ") " + message);
        }
    }
}
