using Draygo.Drag.API;
using Jakaria.Configs;
using Jakaria.Utils;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using SpaceEngineers.Game.ModAPI;
using System;
using System.Collections.Generic;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;
using VRageRender;
using Jakaria.SessionComponents;
using Sandbox.Game.EntityComponents;
using Sandbox.Game;

namespace Jakaria.Components
{
    /// <summary>
    /// Buoyancy, drag and water effects for a cube grid.
    ///
    /// The block pass (one surface query per block and per airtight cell) runs as a background job on the game's worker
    /// pool. The main thread only snapshots the inputs when a sweep is due, polls for completion and publishes the result,
    /// so the per-tick cost on the simulation thread is a handful of microseconds regardless of block count. Forces are
    /// applied every tick from the last published sweep.
    ///
    /// Inside a job the wave surface is sampled once per vertical column of blocks (blocks that share the two grid
    /// coordinates perpendicular to the gravity-aligned grid axis) instead of once per block; a hull that is within 15
    /// degrees of upright evaluates the noise a few hundred times instead of a few thousand.
    /// </summary>
    public class WaterPhysicsComponentGrid : WaterPhysicsComponentBase
    {
        /// <summary>
        /// Static (and docked) grids near the water get no forces; their block states and crush damage are refreshed this often (ticks)
        /// </summary>
        private const int STATIC_PASS_INTERVAL = 120;

        /// <summary>
        /// A block change on a sleeping static grid wakes it within this many ticks (changes coalesce)
        /// </summary>
        private const int STATIC_WAKE_DELAY = 15;

        /// <summary>
        /// Resting grids near the water are refreshed this often (ticks)
        /// </summary>
        private const int RESTING_PASS_INTERVAL = 60;

        /// <summary>
        /// A resting grid is handed back for simulation once its buoyancy-to-weight ratio drifts this far from the value it rested at (tide)
        /// </summary>
        private const float RESTING_IMBALANCE_TOLERANCE = 0.15f;

        /// <summary>
        /// Visual effect requests kept per sweep; a large hull slamming into the water can produce thousands in one pass
        /// </summary>
        private const int MAX_EFFECT_EVENTS = 256;

        /// <summary>
        /// Sweep exceptions written to the log per session
        /// </summary>
        private const int MAX_LOGGED_SWEEP_EXCEPTIONS = 5;

        private static int _loggedSweepExceptions;

        /// <summary>
        /// True if the entity will use airtightness calculations for buoyancy
        /// </summary>
        private bool _useAirtightness = true;

        /// <summary>
        /// True if the entity needs to recalculate airtightness
        /// </summary>
        private bool _needsRecalculateAirtightness;

        /// <summary>
        /// True if the grid has a valid GasSystem Component
        /// </summary>
        private bool _canRecalculateAirtightness = false;

        private float _waterDensityMultiplier;

        private float _dragOptimizer;

        private Vector3 _maxExtent;
        private Vector3 _minExtent;

        private bool _rebuildVolumesArray;
        private double _displacement;

        //Grid Stuff
        public IMyCubeGrid IGrid;
        public MyCubeGrid Grid;
        private Dictionary<Vector3I, BlockVolumeData> _blockVolumesRaw;
        private BlockVolumeData[] _blockVolumes;

        /// <summary>
        /// Airtight room cells as a list (for indexed iteration). Replaced wholesale on every recalculation so a sweep in
        /// progress keeps iterating its own snapshot.
        /// </summary>
        private List<Vector3I> _airtightBlocks;

        /// <summary>
        /// Airtight room cells as a set (for O(1) membership tests). Replaced wholesale like <see cref="_airtightBlocks"/>.
        /// </summary>
        private HashSet<Vector3I> _airtightSet;

        private int _blocksUnderwater;
        private int _gasBlocks;

        /// <summary>
        /// Functional-state changes requested from main-thread callbacks (working-state changes), applied at the start of the next update
        /// </summary>
        private readonly List<FunctionalBlockState> _newBlockStates = new List<FunctionalBlockState>();
        private readonly List<IMyOxygenRoom> _oxygenRooms = new List<IMyOxygenRoom>();

        //Background sweep
        private SweepJob _job;
        private ParallelTasks.Task _jobTask;
        private bool _jobRunning;
        private int _ticksSinceSweep;

        /// <summary>
        /// True while the grid is dynamic but physically fixed (landing gear or connector locked to a station): the engine
        /// discards forces on such a body, so it is treated like a station until it is released.
        /// </summary>
        private bool _moored;

        /// <summary>
        /// Set by an external controller (the server-side rest plugin) once the hull is at equilibrium and its Havok body
        /// has been deactivated. While true no forces are applied; the sweep still runs slowly so block states and the
        /// equilibrium check stay current. Cleared by the mod itself on any event that invalidates the rest.
        /// </summary>
        public bool Resting
        {
            get { return _resting; }
            set
            {
                if (_resting == value)
                    return;

                _resting = value;
                SleepTicks = 0;

                if (value)
                {
                    _restRatio = GetBuoyancyRatio();
                }
                else
                {
                    NeedsRecalculateBuoyancy = true;
                }
            }
        }

        private bool _resting;
        private float _restRatio;

        /// <summary>
        /// Buoyancy force divided by weight: 1 at equilibrium
        /// </summary>
        public float GetBuoyancyRatio()
        {
            if (Grid.Physics == null || Grid.Physics.Mass <= 0 || _gravityStrength <= 0)
                return 0;

            return BuoyancyForce.Length() / (Grid.Physics.Mass * _gravityStrength);
        }

        //Client Effects
        private MyBillboard[] _cobIndicators;
        private List<AnimatedBillboard> _wakes;

        private readonly WaterSettingsComponent _settingsComponent;
        private readonly BlockDamageComponent _damageComponent;
        private readonly WaterAPIComponent _apiComponent;

        private static readonly BlockConfig _fallbackBlockConfig = CreateFallbackBlockConfig();

        public WaterPhysicsComponentGrid() : base()
        {
            _settingsComponent = Session.Instance.TryGet<WaterSettingsComponent>();
            _damageComponent = Session.Instance.TryGet<BlockDamageComponent>();
            _apiComponent = Session.Instance.TryGet<WaterAPIComponent>();
        }

        private static BlockConfig CreateFallbackBlockConfig()
        {
            BlockConfig config = new BlockConfig
            {
                Volume = 0,
            };
            config.Init(null);
            return config;
        }

        /// <summary>
        /// Initalize the component
        /// </summary>
        public override void OnAddedToContainer()
        {
            IGrid = Entity as IMyCubeGrid;
            Grid = Entity as MyCubeGrid;

            base.OnAddedToContainer();

            if (MyAPIGateway.Session?.SessionSettings != null)
                _useAirtightness = MyAPIGateway.Session.SessionSettings.EnableOxygen && MyAPIGateway.Session.SessionSettings.EnableOxygenPressurization;

            NeedsRecalculateBuoyancy = true;

            _airtightBlocks = new List<Vector3I>();
            _airtightSet = new HashSet<Vector3I>();

            IGrid.OnBlockAdded += IGrid_OnBlockAdded;
            IGrid.OnBlockRemoved += IGrid_OnBlockRemoved;
            Grid.OnStaticChanged += Grid_OnStaticChanged;

            if (!_canRecalculateAirtightness && Grid.GridSystems != null && IGrid.GasSystem != null)
            {
                _canRecalculateAirtightness = true;
                IGrid.GasSystem.OnProcessingDataComplete += RecalculateAirtightness;
            }

            _blockVolumesRaw = new Dictionary<Vector3I, BlockVolumeData>();
            _recalculateFrequency = WaterUtils.CalculateUpdateFrequency(Grid);

            SeedExistingBlocks();
        }

        /// <summary>
        /// Normally the component attaches before any block exists (OnEntityCreate). If a grid reaches us with blocks already
        /// present, pick them up here instead of leaving the grid without buoyancy forever.
        /// </summary>
        private void SeedExistingBlocks()
        {
            if (Grid.BlocksCount == 0)
                return;

            List<IMySlimBlock> blocks = new List<IMySlimBlock>(Grid.BlocksCount);
            IGrid.GetBlocks(blocks);

            for (int i = 0; i < blocks.Count; i++)
            {
                IGrid_OnBlockAdded(blocks[i]);
            }
        }

        /// <summary>
        /// Called before the entity is removed from the scene.
        /// </summary>
        public override void OnBeforeRemovedFromContainer()
        {
            base.OnBeforeRemovedFromContainer();

            if (_canRecalculateAirtightness && Grid.GridSystems != null && IGrid.GasSystem != null)
                IGrid.GasSystem.OnProcessingDataComplete -= RecalculateAirtightness;

            CancelJob(true);
            Cleanup();

            if (_apiComponent != null && _apiComponent.DragClientAPI.Heartbeat)
            {
                DragClientAPI.DragObject value;
                _apiComponent.DragObjects.TryRemove(IGrid, out value);
            }

            IGrid.OnBlockRemoved -= IGrid_OnBlockRemoved;
            IGrid.OnBlockAdded -= IGrid_OnBlockAdded;
            Grid.OnStaticChanged -= Grid_OnStaticChanged;

            if (_blockVolumes != null)
                foreach (var block in _blockVolumes)
                {
                    if (block != null && !block.Removed && block.CorrectState != null && block.Block.FatBlock != null)
                    {
                        IMyFunctionalBlock functionalBlock = block.Block.FatBlock as IMyFunctionalBlock;

                        if (functionalBlock != null)
                        {
                            functionalBlock.Enabled = block.CorrectState.Value;
                            block.CorrectState = null;
                        }
                    }
                }
        }

        /// <summary>
        /// Static <-> dynamic conversions need an immediate, complete pass: a station cut loose must float right away
        /// </summary>
        private void Grid_OnStaticChanged(MyCubeGrid grid, bool isStatic)
        {
            Resting = false;
            NeedsRecalculateBuoyancy = true;
            SleepTicks = 0;
            _recalculateFrequency = WaterUtils.CalculateUpdateFrequency(Grid);
        }

        /// <summary>
        /// A weld (docking), unweld or body rebuild replaces or reactivates the Havok body: a rested hull is no longer at
        /// rest. Releasing the rest queues a sweep; for a hull that was not resting this is a no-op, so block welding
        /// (which also raises the event through mass updates) does not change the sweep cadence.
        /// </summary>
        protected override void OnPhysicsChanged()
        {
            base.OnPhysicsChanged();
            Resting = false;
        }

        protected override void OnSimulatePhysicsChanged(bool value)
        {
            if (value)
            {
                if (_useAirtightness)
                    _needsRecalculateAirtightness = true;
            }

            _recalculateFrequency = WaterUtils.CalculateUpdateFrequency(Grid);
        }

        /// <summary>
        /// Removes any persistent data
        /// </summary>
        private void Cleanup()
        {
            if (_cobIndicators != null)
            {
                foreach (var indicator in _cobIndicators)
                {
                    if (indicator != null)
                        MyTransparentGeometry.RemovePersistentBillboard(indicator);
                }

                _cobIndicators = null;
            }

            if (_wakes != null)
            {
                lock (_wakes)
                    foreach (var Wake in _wakes)
                    {
                        if (Wake.InScene)
                            MyTransparentGeometry.RemovePersistentBillboard(Wake.Billboard);
                    }

                _wakes = null;
            }
        }

        /// <summary>
        /// A block change on a sleeping static grid should be reflected soon, but many changes in a row (welding) coalesce
        /// </summary>
        private void OnBlocksChanged()
        {
            _rebuildVolumesArray = true;
            _recalculateFrequency = WaterUtils.CalculateUpdateFrequency(Grid);

            //A hull that changes shape or mass is no longer at its rested equilibrium
            Resting = false;

            if (Grid.IsStatic || _moored)
            {
                if (SleepTicks > STATIC_WAKE_DELAY)
                    SleepTicks = STATIC_WAKE_DELAY;
            }
        }

        /// <summary>
        /// When a block is removed from the Grid. The volume array is rebuilt lazily at the start of the next sweep;
        /// the entry is flagged so a sweep in progress skips it.
        /// </summary>
        private void IGrid_OnBlockRemoved(IMySlimBlock block)
        {
            if (block.FatBlock != null)
                block.FatBlock.IsWorkingChanged -= IGrid_OnBlockIsWorkingChanged;

            BlockVolumeData data;
            if (_blockVolumesRaw.TryGetValue(block.Position, out data))
            {
                data.Removed = true;
                _blockVolumesRaw.Remove(block.Position);

                OnBlocksChanged();

                if (block.FatBlock != null)
                {
                    if (block.FatBlock is IMyAirVent)
                    {
                        _gasBlocks--;

                        //Temporary solution for grids without gasblocks. New collections: a sweep in progress keeps its snapshot.
                        if (_gasBlocks == 0)
                        {
                            _airtightBlocks = new List<Vector3I>();
                            _airtightSet = new HashSet<Vector3I>();
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Block is added to the Grid. Whether it is underwater, and the functional state that follows from that, is decided by
        /// the next sweep (<see cref="BlockVolumeData.NeedsStateCheck"/>); evaluating the surface here cost one noise sample per
        /// block on every grid load and paste, immediately followed by the same sample in the first sweep.
        /// </summary>
        private void IGrid_OnBlockAdded(IMySlimBlock block)
        {
            if (block.CubeGrid == IGrid)
            {
                OnBlocksChanged();

                if (_airtightSet == null || !_airtightSet.Contains(block.Position))
                {
                    BlockConfig config;
                    if (!WaterData.BlockConfigs.TryGetValue(block.BlockDefinition.Id, out config))
                        config = _fallbackBlockConfig;

                    BlockVolumeData previous;
                    if (_blockVolumesRaw.TryGetValue(block.Position, out previous))
                        previous.Removed = true;

                    BlockVolumeData data = new BlockVolumeData(block, config);
                    data.NeedsStateCheck = true;
                    _blockVolumesRaw[block.Position] = data;
                }

                if (block.FatBlock != null)
                {
                    block.FatBlock.IsWorkingChanged += IGrid_OnBlockIsWorkingChanged;

                    if (block.FatBlock is IMyAirVent)
                    {
                        _gasBlocks++;
                    }
                }
            }
        }

        private void QueueBlockState(IMyFunctionalBlock block, bool enabled)
        {
            lock (_newBlockStates)
            {
                _newBlockStates.Add(new FunctionalBlockState
                {
                    Block = block,
                    Enabled = enabled
                });
            }
        }

        private void ApplyQueuedBlockStates()
        {
            if (_newBlockStates.Count == 0)
                return;

            lock (_newBlockStates)
            {
                for (int i = 0; i < _newBlockStates.Count; i++)
                    ApplyBlockState(_newBlockStates[i]);

                _newBlockStates.Clear();
            }
        }

        private static void ApplyBlockState(FunctionalBlockState state)
        {
            if (state.Block != null && !state.Block.Closed && !state.Block.MarkedForClose)
                state.Block.Enabled = state.Enabled;
        }

        /// <summary>
        /// Called after a block's power state changes. Used to prevent blocks from working when they shouldn't (FunctionalUnderwater/FunctionalAbovewater)
        /// </summary>
        private void IGrid_OnBlockIsWorkingChanged(IMyCubeBlock block)
        {
            IMyFunctionalBlock functionalBlock = block as IMyFunctionalBlock;
            if (functionalBlock != null)
            {
                BlockVolumeData blockData;
                if (block.IsWorking && _blockVolumesRaw.TryGetValue(block.Position, out blockData))
                {
                    //Record that the block was wanted on, so the sweep restores it when it crosses the surface the other way
                    if (blockData.CurrentlyUnderwater)
                    {
                        if (!blockData.Config.FunctionalUnderWater)
                        {
                            blockData.CorrectState = true;
                            QueueBlockState(functionalBlock, false);
                        }
                    }
                    else
                    {
                        if (!blockData.Config.FunctionalAboveWater)
                        {
                            blockData.CorrectState = true;
                            QueueBlockState(functionalBlock, false);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Called when the grid's airtightness is recalculated. Builds fresh collections and swaps them in, so a sweep that is
        /// still iterating the previous ones is unaffected.
        /// </summary>
        private void RecalculateAirtightness()
        {
            List<Vector3I> cells = new List<Vector3I>(_airtightBlocks != null ? Math.Max(_airtightBlocks.Count, 16) : 16);
            HashSet<Vector3I> set = new HashSet<Vector3I>();

            if (IGrid.GasSystem != null && !IGrid.GasSystem.IsProcessingData)
            {
                _oxygenRooms.Clear();
                if (IGrid.GasSystem.GetRooms(_oxygenRooms))
                {
                    foreach (var room in _oxygenRooms)
                    {
                        if (room.IsAirtight && room.BlockCount > 0)
                        {
                            foreach (var cell in room.Blocks)
                            {
                                if (set.Add(cell))
                                    cells.Add(cell);
                            }
                        }
                    }
                }
            }

            _airtightBlocks = cells;
            _airtightSet = set;
            _needsRecalculateAirtightness = false;
        }

        /// <summary>
        /// Secondary simulation method for updating low priority/frequency stuff like drowning
        /// </summary>
        public override void UpdateAfter60()
        {
            base.UpdateAfter60();

            if (Session.Instance.IsClient)
                Grid.ForceDisablePrediction = ClosestWater != null && PercentUnderwater > 0;

            //Recalculate Pressure, Density
            if (ClosestWater != null && Entity.Physics != null)
            {
                Assert.NotNull(Grid, "The Grid is null");
                Assert.NotNull(IGrid, "The IGrid is null");

                Assert.NotNull(ClosestWater.Settings, "The settings is null");
                Assert.NotNull(ClosestWater.Settings.Material, "The material is null");

                _waterDensityMultiplier = ClosestWater.Settings.Material.Density / 1000f;

                if (_useAirtightness)
                {
                    if (!_canRecalculateAirtightness && IGrid.GasSystem != null)
                    {
                        _canRecalculateAirtightness = true;
                        _needsRecalculateAirtightness = true;
                        IGrid.GasSystem.OnProcessingDataComplete += RecalculateAirtightness;
                    }
                }
            }
        }

        /// <summary>
        /// Simulation method for physics
        /// </summary>
        public override void UpdateAfter1()
        {
            base.UpdateAfter1();

            if (Entity.Physics == null)
                return;

            if (ClosestWater == null)
            {
                //No water in range at all (left the planet): same handling as leaving the water
                DropWaterState();
                return;
            }

            if (!Entity.InScene || Entity.MarkedForClose || (!SimulatePhysics && Vector3.IsZero(_gravity)))
                return;

            if (_needsRecalculateAirtightness)
                RecalculateAirtightness();

            ApplyQueuedBlockStates();

            try
            {
                if (NearWater && FluidDepth < Entity.PositionComp.WorldVolume.Radius)
                {
                    //A dynamic grid locked to a station (landing gear, connector) shares the station's fixed body: forces are
                    //discarded by the engine, so only block states and crush damage matter until it is released.
                    bool moored = !Grid.IsStatic && Entity.Physics.IsStatic;
                    if (moored != _moored)
                    {
                        _moored = moored;
                        Resting = false;
                        NeedsRecalculateBuoyancy = true;
                    }

                    if (Grid.IsStatic || moored)
                    {
                        UpdateStatic();
                    }
                    else if (Resting)
                    {
                        UpdateResting();
                    }
                    else
                    {
                        UpdateDynamic();
                    }
                }
                else
                {
                    DropWaterState();
                }
            }
            catch (Exception e)
            {
                if (!MyAPIGateway.Utilities.IsDedicated)
                    MyAPIGateway.Utilities.ShowNotification("Water Error on Grid. Phys-" + SimulatePhysics, 16 * _recalculateFrequency);

                NeedsRecalculateBuoyancy = true;

                WaterUtils.WriteLog(e.ToString());
            }
        }

        /// <summary>
        /// Stations and docked grids cannot move, so forces are pointless. Only block states (functional above/below water),
        /// crush damage and effects matter, and those change with the tide, so a slow refresh is enough.
        /// The component sleeps between refreshes, or until a block changes or the grid is released.
        /// </summary>
        private void UpdateStatic()
        {
            if (_jobRunning)
            {
                bool valid = ReapJob();
                if (_jobRunning)
                    return;

                if (valid)
                    PublishJob();

                //A failed or discarded sweep still counts as this interval's refresh (no retry storm); a block change that
                //arrived while the sweep ran is picked up after the short wake delay instead of the full interval
                SleepTicks = _rebuildVolumesArray ? STATIC_WAKE_DELAY : STATIC_PASS_INTERVAL - 1;
                return;
            }

            if (!StartJob(STATIC_PASS_INTERVAL))
                SleepTicks = STATIC_PASS_INTERVAL - 1;
        }

        /// <summary>
        /// A hull the rest controller has put to sleep: no forces, a slow full pass to keep block states current and to
        /// notice when the tide has moved the surface enough that the hull must be woken and re-floated.
        /// </summary>
        private void UpdateResting()
        {
            if (_jobRunning)
            {
                bool valid = ReapJob();
                if (_jobRunning)
                    return;

                if (valid)
                {
                    PublishJob();

                    if (_blocksUnderwater <= 0 || Math.Abs(GetBuoyancyRatio() - _restRatio) > RESTING_IMBALANCE_TOLERANCE)
                    {
                        Resting = false;
                        return;
                    }
                }

                SleepTicks = RESTING_PASS_INTERVAL - 1;
                return;
            }

            if (!StartJob(RESTING_PASS_INTERVAL))
                Resting = false;
        }

        /// <summary>
        /// Moving grids: a sweep is started every <see cref="WaterPhysicsComponentBase._recalculateFrequency"/> ticks, or
        /// at once when something demands it (spawn, paste, unlock, undock). Forces are applied every tick from the last
        /// published sweep.
        /// </summary>
        private void UpdateDynamic()
        {
            if (_jobRunning && ReapJob())
                PublishJob();

            if (!_jobRunning)
            {
                _ticksSinceSweep++;

                if (NeedsRecalculateBuoyancy || _ticksSinceSweep >= _recalculateFrequency)
                    StartJob(_recalculateFrequency);
            }

            ApplyForces();
        }

        /// <summary>
        /// The grid left the water (or lost its water entirely): drop the stale forces, discard any sweep in flight (its
        /// block-state events are still applied by <see cref="ReapJob"/>) and, once no worker can be touching them, the caches
        /// </summary>
        private void DropWaterState()
        {
            if (_blocksUnderwater <= 0 && _displacement <= 0 && !_jobRunning)
                return;

            ReapJob();
            ClearBuoyancy();

            if (!_jobRunning && _job != null)
                _job.ReleaseCaches();
        }

        private void ClearBuoyancy()
        {
            Resting = false;
            CenterOfBuoyancy = Vector3D.Zero;
            CenterOfBuoyancyLocal = Vector3D.Zero;
            BuoyancyForce = Vector3.Zero;
            _blocksUnderwater = 0;
            _displacement = 0;
            _dragOptimizer = 0;
            PercentUnderwater = 0;

            if (_jobRunning)
                _job.Cancelled = true;
        }

        /// <summary>
        /// Consumes a finished sweep. Returns true when its buoyancy result should be published: it completed, was not
        /// cancelled, and was computed against the water the grid is still in. The block-state requests it collected are
        /// applied here in every case, because the worker already committed the per-block state they mirror.
        /// </summary>
        private bool ReapJob()
        {
            if (!_jobRunning || !_job.Done)
                return false;

            _jobRunning = false;

            bool valid = !_job.Cancelled && !_job.Failed && _job.Water == ClosestWater;

            List<SweepEvent> events = _job.Events;
            if (events.Count > 0)
            {
                ReplayEvents(events, valid && _renderComponent != null && _effectsComponent != null);
                events.Clear();
            }

            return valid;
        }

        /// <summary>
        /// Snapshots everything a sweep needs and hands it to the worker pool. Returns false when there is nothing to sweep.
        /// </summary>
        /// <param name="sweepInterval">Ticks between sweeps on the current path; scales the per-sweep crush damage</param>
        private bool StartJob(int sweepInterval)
        {
            NeedsRecalculateBuoyancy = false;
            _ticksSinceSweep = 0;

            if (_job == null)
                _job = new SweepJob();

            if (_rebuildVolumesArray)
            {
                _blockVolumes = new BlockVolumeData[_blockVolumesRaw.Count];
                _blockVolumesRaw.Values.CopyTo(_blockVolumes, 0);
                _rebuildVolumesArray = false;
                _job.OccupancyVersion++;
            }

            int count = _blockVolumes != null ? _blockVolumes.Length : 0;
            if (count == 0)
            {
                ClearBuoyancy();
                return false;
            }

            MyPhysicsComponentBase physics = Grid.Physics;
            WaterComponent water = ClosestWater;
            float gridSize = Grid.GridSize;

            _waterDensityMultiplier = water.Settings.Material.Density / 1000f;

            SweepJob job = _job;
            job.Volumes = _blockVolumes;
            job.VolumeCount = count;
            job.AirtightCells = (SimulatePhysics && _useAirtightness) ? _airtightBlocks : null;
            job.AirtightSet = _airtightSet;
            job.Water = water;
            job.GridToWater = Grid.WorldMatrix * water.WorldMatrixInv;
            job.WaterToWorld = water.WorldMatrix;
            job.WaveModifier = WaveModifier;
            job.GridSize = gridSize;
            job.AirtightVolumeMultiplier = (gridSize * gridSize * gridSize) * ((Grid.GridSizeEnum == MyCubeSize.Large) ? WaterData.AirtightnessCoefficientLarge : WaterData.AirtightnessCoefficientSmall);
            job.FluidPressure = FluidPressure;
            job.SimulatePhysics = SimulatePhysics;
            job.ClientEffects = _renderComponent != null && _effectsComponent != null;
            job.DrawWakes = water.Settings.Material.DrawWakes && _wakes != null;
            job.DrawSplashes = water.Settings.Material.DrawSplashes;
            job.ImpactDamage = Grid.BlocksDestructionEnabled && Grid.GridGeneralDamageModifier != 0;
            job.DamageComponent = _damageComponent;
            job.CrushDamagePerSweep = water.Settings.CrushDamage * (Math.Max(sweepInterval, 1) + 1);
            job.WaterDensityMultiplier = _waterDensityMultiplier;
            job.ImpactDamageSpeed = WaterData.GridImpactDamageSpeed / Math.Max(_waterDensityMultiplier, 0.001f);
            job.RecalculateFrequency = _recalculateFrequency;

            //The center of mass accessor dereferences the rigid body; a positive mass guarantees there is one
            if (!physics.IsStatic && physics.Mass > 0)
            {
                job.LinearVelocity = physics.LinearVelocity;
                job.AngularVelocity = physics.AngularVelocity;
                job.CenterOfMassWorld = physics.CenterOfMassWorld;
            }
            else
            {
                job.LinearVelocity = Vector3.Zero;
                job.AngularVelocity = Vector3.Zero;
                job.CenterOfMassWorld = Grid.PositionComp.WorldAABB.Center;
            }

            job.FluidVelocity = FluidVelocity;
            job.GravityDirection = _gravityDirection;
            job.GridMin = IGrid.Min;
            job.GridMax = IGrid.Max;

            job.Done = false;
            job.Cancelled = false;
            job.Failed = false;

            //Only mark the job as running once the scheduler has accepted it; a throw here must not leave the grid waiting forever
            _jobTask = MyAPIGateway.Parallel.Start(job.RunAction);
            _jobRunning = true;
            return true;
        }

        /// <summary>
        /// Abandons a sweep in flight. The worker checks the flag between blocks; waiting is only needed when the component
        /// is going away and must not race the worker on block data.
        /// </summary>
        private void CancelJob(bool wait)
        {
            if (!_jobRunning)
                return;

            _job.Cancelled = true;

            if (wait)
            {
                try
                {
                    _jobTask.Wait();
                }
                catch (Exception)
                {
                }
            }

            _jobRunning = false;
        }

        /// <summary>
        /// Publishes a completed sweep as the live buoyancy state and replays the block-state and effect requests it collected
        /// </summary>
        private void PublishJob()
        {
            SweepJob job = _job;
            float gridSize = Grid.GridSize;

            _blocksUnderwater = job.Acc.Count;
            _displacement = job.Acc.Displacement + job.AirtightDisplacement;

            if (job.SimulatePhysics)
            {
                if (_displacement > 0)
                {
                    Vector3D centerSum = job.Acc.CenterSum + job.AirtightCenter;

                    PercentUnderwater = ((float)_blocksUnderwater / Math.Max(1, job.VolumeCount));
                    CenterOfBuoyancyLocal = centerSum / _displacement;
                    CenterOfBuoyancy = Grid.GridIntegerToWorld(centerSum / _displacement);

                    if (job.Acc.Count > 0)
                    {
                        _minExtent = job.Acc.MinExtent * gridSize - Grid.GridSizeHalfVector;
                        _maxExtent = job.Acc.MaxExtent * gridSize + Grid.GridSizeHalfVector;
                    }
                    else
                    {
                        //Only airtight cells are submerged: no block extents, the drag falls back to one block's cross-section
                        _minExtent = _maxExtent = CenterOfBuoyancyLocal * gridSize;
                    }

                    _dragOptimizer = ClosestWater.Settings.Material.Density * MyEngineConstants.PHYSICS_STEP_SIZE_IN_SECONDS;
                    UpdateBuoyancyForce();
                }
                else
                {
                    ClearBuoyancy();
                }
            }

            if (job.SimulatePhysics && _renderComponent != null)
            {
                UpdateEffects();
            }
        }

        private void UpdateBuoyancyForce()
        {
            BuoyancyForce = -_gravity * (float)(ClosestWater.Settings.Material.Density * _displacement * ClosestWater.Settings.Buoyancy);
        }

        /// <summary>
        /// Applies what the sweep asked for, on the main thread (billboards, particles and sounds are not thread safe).
        /// Block-state requests are always applied; the visual ones only when the sweep is being published on a client.
        /// </summary>
        private void ReplayEvents(List<SweepEvent> events, bool visuals)
        {
            WaterComponent water = ClosestWater;
            float gridSize = IGrid.GridSize;

            for (int i = 0; i < events.Count; i++)
            {
                SweepEvent e = events[i];
                Vector3D position = e.Position;

                switch (e.Kind)
                {
                    case SweepEventKind.SetEnabled:
                        ApplyBlockState(new FunctionalBlockState { Block = e.FunctionalBlock, Enabled = e.Flag });
                        break;

                    case SweepEventKind.DamageEffectOff:
                        {
                            IMyCubeBlock fatBlock = e.Block.Block.FatBlock;
                            if (fatBlock != null && !fatBlock.MarkedForClose)
                                fatBlock.SetDamageEffect(false);
                        }
                        break;
                }

                if (!visuals)
                    continue;

                switch (e.Kind)
                {
                    case SweepEventKind.Bubble:
                        _effectsComponent.CreateBubble(ref position, e.Scalar);
                        break;

                    case SweepEventKind.Wake:
                        if (_wakes != null && water.Settings.Material.DrawWakes)
                        {
                            float radius = e.Scalar;
                            MyQuadD quad = new MyQuadD()
                            {
                                Point0 = water.GetClosestSurfacePointGlobal(position + ((_renderComponent.GravityAxisA - _renderComponent.GravityAxisB) * radius), ref WaveModifier),
                                Point1 = water.GetClosestSurfacePointGlobal(position + ((_renderComponent.GravityAxisA + _renderComponent.GravityAxisB) * radius), ref WaveModifier),
                                Point2 = water.GetClosestSurfacePointGlobal(position + ((-_renderComponent.GravityAxisA + _renderComponent.GravityAxisB) * radius), ref WaveModifier),
                                Point3 = water.GetClosestSurfacePointGlobal(position + ((-_renderComponent.GravityAxisA - _renderComponent.GravityAxisB) * radius), ref WaveModifier),
                            };

                            lock (_wakes)
                                _wakes.Add(new AnimatedBillboard(WaterData.FoamMaterial, WaterData.FoamUVSize, new Vector2(MyUtils.GetRandomInt(0, 4) / 4f, 0f), quad, e.Vector, 60, true, true, WaterData.WakeColor, _renderComponent.AmbientColorIntensity));
                        }
                        break;

                    case SweepEventKind.EnterSplash:
                        _effectsComponent.CreateSplash(position, e.Scalar, true);
                        break;

                    case SweepEventKind.ExitSplash:
                        {
                            _effectsComponent.CreateSplash(position, gridSize * (_speed / 5f), true);

                            lock (_effectsComponent.SimulatedSplashes)
                                _effectsComponent.SimulatedSplashes.Add(new SimulatedSplash(position, e.Vector + (MyUtils.GetRandomVector3Normalized() * 3f), gridSize * 1.5f, water));

                            MatrixD matrix = MatrixD.CreateWorld(position, -_renderComponent.CameraGravityDirection, _renderComponent.GravityAxisA);

                            MyParticleEffect effect;
                            if (MyParticlesManager.TryCreateParticleEffect("WaterSplashSmall", ref matrix, ref position, 0, out effect))
                            {
                                effect.UserColorIntensityMultiplier = water.PlanetConfig.ColorIntensity;
                            }
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// Applies buoyancy, drag, vertical damping and angular damping using the last published sweep.
        /// Everything is folded into one body-space force plus one torque and handed to the solver in a single call:
        /// the buoyancy torque is (center of buoyancy - center of mass) x force, and the damping that used to be written
        /// straight into the velocities is expressed as an equivalent force/torque so the body stays under solver control.
        /// </summary>
        private void ApplyForces()
        {
            if (!SimulatePhysics || _displacement <= 0 || Resting)
                return;

            MyPhysicsComponentBase physics = Grid.Physics;
            if (physics.IsStatic)
                return;

            float mass = physics.Mass;
            if (mass <= 0)
                return;

            //Gravity direction and strength follow the hull between sweeps
            UpdateBuoyancyForce();

            const float dt = MyEngineConstants.PHYSICS_STEP_SIZE_IN_SECONDS;
            MatrixD worldMatrix = Grid.PositionComp.WorldMatrixRef;
            MatrixD worldMatrixInv = Grid.PositionComp.WorldMatrixInvScaled;

            Vector3 worldForce = Vector3.Zero;
            Vector3 worldTorque = Vector3.Zero;

            //Buoyancy, applied at the center of buoyancy
            if (!Vector3.IsZero(BuoyancyForce, 1e-4f) && BuoyancyForce.IsValid())
            {
                worldForce += BuoyancyForce;

                Vector3 lever = (Vector3)(Grid.GridIntegerToWorld(CenterOfBuoyancyLocal) - physics.CenterOfMassWorld);
                worldTorque += Vector3.Cross(lever, BuoyancyForce);
            }

            Vector3 localExtents = _maxExtent - _minExtent;

            if (localExtents.X == 0)
                localExtents.X = Grid.GridSize;
            if (localExtents.Y == 0)
                localExtents.Y = Grid.GridSize;
            if (localExtents.Z == 0)
                localExtents.Z = Grid.GridSize;

            Vector3 localSize = Vector3.Abs(localExtents);

            //Drag
            if (_speed > 0.001f)
            {
                Vector3 localVelocity = Vector3.TransformNormal(_velocity, worldMatrixInv);

                DragForce.X = _dragOptimizer * (localVelocity.X * localVelocity.X) * (localSize.Z * localSize.Y) * -Math.Sign(localVelocity.X);
                DragForce.Y = _dragOptimizer * (localVelocity.Y * localVelocity.Y) * (localSize.X * localSize.Z) * -Math.Sign(localVelocity.Y);
                DragForce.Z = _dragOptimizer * (localVelocity.Z * localVelocity.Z) * (localSize.X * localSize.Y) * -Math.Sign(localVelocity.Z);

                worldForce += Vector3.TransformNormal((Vector3)DragForce, worldMatrix);

                //Vertical viscosity damping. Was: LinearVelocity -= k * v_vertical each tick. The same first-order effect as a force is m * k * v / dt.
                float damping = ClosestWater.Settings.Material.Viscosity * _waterDensityMultiplier;
                Vector3 verticalVelocity = _gravityDirection * Vector3.Dot(_velocity, _gravityDirection);
                worldForce -= verticalVelocity * (damping * mass / dt);

                if (_settingsComponent != null && _settingsComponent.Settings.ShowDebug)
                {
                    Vector3 center = (_minExtent + _maxExtent) * 0.5f;
                    uint renderId = Grid.Render.GetRenderObjectID();

                    Vector3 positionX = new Vector3(center.X + (localExtents.X / 2) * Math.Sign(localVelocity.X), center.Y, center.Z);
                    Vector3 positionY = new Vector3(center.X, center.Y + (localExtents.Y / 2) * Math.Sign(localVelocity.Y), center.Z);
                    Vector3 positionZ = new Vector3(center.X, center.Y, center.Z + (localExtents.Z / 2) * Math.Sign(localVelocity.Z));

                    MyTransparentGeometry.AddLocalPointBillboard(WaterData.BlankMaterial, Color.Red, positionX, renderId, Grid.GridSize, 0, MyBillboard.BlendTypeEnum.AdditiveTop);
                    MyTransparentGeometry.AddLocalPointBillboard(WaterData.BlankMaterial, Color.Green, positionY, renderId, Grid.GridSize, 0, MyBillboard.BlendTypeEnum.AdditiveTop);
                    MyTransparentGeometry.AddLocalPointBillboard(WaterData.BlankMaterial, Color.Blue, positionZ, renderId, Grid.GridSize, 0, MyBillboard.BlendTypeEnum.AdditiveTop);

                    MyTransparentGeometry.AddLocalLineBillboard(WaterData.BlankMaterial, Color.Red, positionX, renderId, Vector3.Right * Math.Sign(localVelocity.X), localVelocity.X, Grid.GridSizeQuarter, MyBillboard.BlendTypeEnum.AdditiveTop);
                    MyTransparentGeometry.AddLocalLineBillboard(WaterData.BlankMaterial, Color.Green, positionY, renderId, Vector3.Up * Math.Sign(localVelocity.Y), localVelocity.Y, Grid.GridSizeQuarter, MyBillboard.BlendTypeEnum.AdditiveTop);
                    MyTransparentGeometry.AddLocalLineBillboard(WaterData.BlankMaterial, Color.Blue, positionZ, renderId, Vector3.Forward * Math.Sign(localVelocity.Z), localVelocity.Z, Grid.GridSizeQuarter, MyBillboard.BlendTypeEnum.AdditiveTop);

                    MyTransparentGeometry.AddLocalLineBillboard(WaterData.BlankMaterial, Color.White, positionX, renderId, Vector3.Right, (float)DragForce.X, Grid.GridSizeQuarter, MyBillboard.BlendTypeEnum.AdditiveTop);
                    MyTransparentGeometry.AddLocalLineBillboard(WaterData.BlankMaterial, Color.White, positionY, renderId, Vector3.Up, (float)DragForce.Y, Grid.GridSizeQuarter, MyBillboard.BlendTypeEnum.AdditiveTop);
                    MyTransparentGeometry.AddLocalLineBillboard(WaterData.BlankMaterial, Color.White, positionZ, renderId, Vector3.Forward, (float)DragForce.Z, Grid.GridSizeQuarter, MyBillboard.BlendTypeEnum.AdditiveTop);
                }
            }

            //Angular Drag. Was: AngularVelocity += drag/mass (body space); AngularVelocity *= 0.9925 each tick.
            //The same angular velocity change is produced as a torque through a box inertia estimate of the hull.
            if (_angularSpeed > 0.001f)
            {
                //https://web.archive.org/web/20160506233549/http://www.randygaul.net/wp-content/uploads/2014/02/RigidBodies_WaterSurface.pdf
                Vector3 bodyAngularVelocity = Vector3.TransformNormal(physics.AngularVelocity, worldMatrixInv);
                Vector3 localAngularVelocity = bodyAngularVelocity * dt;

                Vector3 angularDelta = new Vector3
                {
                    X = ClosestWater.Settings.Material.Density * (localAngularVelocity.X * localAngularVelocity.X) * (localSize.Y * localSize.Z) * -Math.Sign(localAngularVelocity.X),
                    Y = ClosestWater.Settings.Material.Density * (localAngularVelocity.Y * localAngularVelocity.Y) * (localSize.X * localSize.Z) * -Math.Sign(localAngularVelocity.Y),
                    Z = ClosestWater.Settings.Material.Density * (localAngularVelocity.Z * localAngularVelocity.Z) * (localSize.X * localSize.Y) * -Math.Sign(localAngularVelocity.Z),
                };

                angularDelta /= mass;
                angularDelta -= bodyAngularVelocity * (1f - 0.9925f);

                Vector3 size = Grid.PositionComp.LocalAABB.Size;
                Vector3 inertia = new Vector3(
                    mass / 12f * (size.Y * size.Y + size.Z * size.Z),
                    mass / 12f * (size.X * size.X + size.Z * size.Z),
                    mass / 12f * (size.X * size.X + size.Y * size.Y));

                Vector3 bodyTorque = inertia * angularDelta / dt;
                worldTorque += Vector3.TransformNormal(bodyTorque, worldMatrix);
            }

            Vector3 bodyForce = Vector3.TransformNormal(worldForce, worldMatrixInv);
            Vector3 bodyTorqueTotal = Vector3.TransformNormal(worldTorque, worldMatrixInv);

            if (bodyForce.IsValid() && bodyTorqueTotal.IsValid())
            {
                physics.AddForce(MyPhysicsForceType.ADD_BODY_FORCE_AND_BODY_TORQUE, bodyForce, null, bodyTorqueTotal);
            }
        }

        /// <summary>
        /// Returns true if the block is capable of being crushed by water pressure (Exposed to water). Main-thread version
        /// that reads the live grid; the sweep uses its own snapshot (<see cref="SweepJob.CanCrush"/>).
        /// </summary>
        public bool CanCrushBlock(IMySlimBlock block)
        {
            bool airtightAtAll = false;
            bool hasMissingNeighbor = false;

            BlockConfig blockConfig;
            if (WaterData.BlockConfigs.TryGetValue(block.BlockDefinition.Id, out blockConfig))
            {
                if (blockConfig.IsPressurized)
                {
                    airtightAtAll = true;
                }
            }

            HashSet<Vector3I> airtightSet = _airtightSet;

            foreach (var direction in Base6Directions.IntDirections)
            {
                Vector3I tempPosition = block.Position + direction;

                if (!airtightAtAll && airtightSet != null && airtightSet.Contains(tempPosition))
                {
                    airtightAtAll = true;
                    continue;
                }

                if (!hasMissingNeighbor && !IGrid.CubeExists(tempPosition))
                {
                    hasMissingNeighbor = true;
                }

                if (airtightAtAll && hasMissingNeighbor)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Simulation method for updating effects like decals, indicators
        /// </summary>
        private void UpdateEffects()
        {
            if (MyAPIGateway.Utilities.IsDedicated)
                return;

            if (_wakes == null)
            {
                _wakes = new List<AnimatedBillboard>();
            }

            for (int i = _wakes.Count - 1; i >= 0; i--)
            {
                AnimatedBillboard wake = _wakes[i];
                if (wake == null || wake.MarkedForClose)
                {
                    _wakes.RemoveAtFast(i);
                    continue;
                }
                else
                {
                    wake.Simulate();
                    wake.Velocity *= 0.9f;
                }
            }

            if (_settingsComponent.Settings.ShowCenterOfBuoyancy)
            {
                if (_cobIndicators == null)
                {
                    _cobIndicators = new MyBillboard[3];

                    for (int i = 0; i < 3; i++)
                    {
                        _cobIndicators[i] = new MyBillboard()
                        {
                            Color = WaterData.RedColor,
                            ColorIntensity = 10,
                            CustomViewProjection = -1,
                            BlendType = MyBillboard.BlendTypeEnum.AdditiveTop,
                            Material = WaterData.BlankMaterial,
                            UVOffset = Vector2.Zero,
                            UVSize = Vector2.One,
                        };

                        MyTransparentGeometry.AddBillboard(_cobIndicators[i], true);
                    }
                }
                else
                {
                    Vector3D halfExtentsLocal = Grid.PositionComp.LocalAABB.HalfExtents;

                    MyBillboard billboard;
                    Vector3D sideVector;
                    Vector3D cameraNormal = _renderComponent.CameraPosition - CenterOfBuoyancy;
                    Vector3D direction;
                    Vector3D offset;
                    float radius = 0.01f + (((float)cameraNormal.Normalize() / 10f) * 0.01f);

                    //Forward
                    billboard = _cobIndicators[0];
                    direction = Grid.WorldMatrix.Forward;
                    offset = Vector3D.TransformNormal(halfExtentsLocal * Vector3.Forward, Grid.WorldMatrix);
                    sideVector = MyUtils.GetVector3Scaled(Vector3D.Cross(direction, cameraNormal), radius);
                    billboard.Position0 = CenterOfBuoyancy - offset - sideVector;
                    billboard.Position1 = CenterOfBuoyancy + offset - sideVector;
                    billboard.Position2 = CenterOfBuoyancy + offset + sideVector;
                    billboard.Position3 = CenterOfBuoyancy - offset + sideVector;

                    //Right
                    billboard = _cobIndicators[1];
                    direction = Grid.WorldMatrix.Right;
                    offset = Vector3D.TransformNormal(halfExtentsLocal * Vector3.Right, Grid.WorldMatrix);
                    sideVector = MyUtils.GetVector3Scaled(Vector3D.Cross(direction, cameraNormal), radius);
                    billboard.Position0 = CenterOfBuoyancy - offset - sideVector;
                    billboard.Position1 = CenterOfBuoyancy + offset - sideVector;
                    billboard.Position2 = CenterOfBuoyancy + offset + sideVector;
                    billboard.Position3 = CenterOfBuoyancy - offset + sideVector;

                    //Up
                    billboard = _cobIndicators[2];
                    direction = Grid.WorldMatrix.Up;
                    offset = Vector3D.TransformNormal(halfExtentsLocal * Vector3.Up, Grid.WorldMatrix);
                    sideVector = MyUtils.GetVector3Scaled(Vector3D.Cross(direction, cameraNormal), radius);
                    billboard.Position0 = CenterOfBuoyancy - offset - sideVector;
                    billboard.Position1 = CenterOfBuoyancy + offset - sideVector;
                    billboard.Position2 = CenterOfBuoyancy + offset + sideVector;
                    billboard.Position3 = CenterOfBuoyancy - offset + sideVector;
                }
            }
            else if (_cobIndicators != null)
            {
                //Cleanup billboards
                MyTransparentGeometry.RemovePersistentBillboards(_cobIndicators);

                _cobIndicators = null;
            }
        }

        /// <summary>
        /// Accumulation of a buoyancy pass
        /// </summary>
        private struct BuoyancyAccumulator
        {
            public double Displacement;
            public Vector3D CenterSum;
            public int Count;
            public Vector3 MinExtent;
            public Vector3 MaxExtent;

            public void Reset()
            {
                Displacement = 0;
                CenterSum = Vector3D.Zero;
                Count = 0;
                MinExtent = Vector3.MaxValue;
                MaxExtent = Vector3.MinValue;
            }
        }

        private enum SweepEventKind : byte
        {
            /// <summary>Enable/disable a functional block (never dropped)</summary>
            SetEnabled,
            /// <summary>Stop the damage particle effect of a broken block that is underwater (never dropped)</summary>
            DamageEffectOff,
            Bubble,
            Wake,
            EnterSplash,
            ExitSplash,
        }

        /// <summary>
        /// Something the sweep wants done on the main thread
        /// </summary>
        private struct SweepEvent
        {
            public SweepEventKind Kind;
            public BlockVolumeData Block;
            public IMyFunctionalBlock FunctionalBlock;
            public Vector3D Position;
            public Vector3 Vector;
            public float Scalar;
            public bool Flag;
        }

        /// <summary>
        /// One buoyancy sweep over every block and airtight cell, run on a worker thread. All inputs are plain snapshots
        /// taken on the main thread; the only engine objects it touches are the slim blocks (immutable position/extent
        /// fields, racy-but-harmless reads of integrity and fat-block state) and the water component's surface query.
        /// Everything with side effects is queued as a <see cref="SweepEvent"/> or goes through the lock-protected damage component.
        /// </summary>
        private sealed class SweepJob
        {
            /// <summary>
            /// Column sharing needs the chosen grid axis within this cosine of the local up direction (15 degrees)
            /// </summary>
            private const double COLUMN_MIN_ALIGNMENT = 0.966;

            /// <summary>
            /// Largest footprint (cells) the column cache is allocated for; bigger grids evaluate the surface per block
            /// </summary>
            private const int MAX_COLUMN_CELLS = 262144;

            //Inputs
            public BlockVolumeData[] Volumes;
            public int VolumeCount;
            public List<Vector3I> AirtightCells;
            public HashSet<Vector3I> AirtightSet;
            public WaterComponent Water;
            public MatrixD GridToWater;
            public MatrixD WaterToWorld;
            public WaveModifier WaveModifier;
            public float GridSize;
            public float AirtightVolumeMultiplier;
            public float FluidPressure;
            public bool SimulatePhysics;
            public bool ClientEffects;
            public bool DrawWakes;
            public bool DrawSplashes;
            public bool ImpactDamage;
            public BlockDamageComponent DamageComponent;
            public float CrushDamagePerSweep;
            public float WaterDensityMultiplier;
            public float ImpactDamageSpeed;
            public int RecalculateFrequency;
            public Vector3 LinearVelocity;
            public Vector3 AngularVelocity;
            public Vector3D CenterOfMassWorld;
            public Vector3 FluidVelocity;
            public Vector3 GravityDirection;
            public Vector3I GridMin;
            public Vector3I GridMax;

            /// <summary>
            /// Bumped by the owner whenever the block set changes, so the cube occupancy snapshot is rebuilt
            /// </summary>
            public int OccupancyVersion;

            //Outputs
            public BuoyancyAccumulator Acc;
            public double AirtightDisplacement;
            public Vector3D AirtightCenter;
            public readonly List<SweepEvent> Events = new List<SweepEvent>();

            public volatile bool Done;
            public volatile bool Cancelled;
            public volatile bool Failed;

            public readonly Action RunAction;

            private int _effectEvents;

            //Cube occupancy snapshot for the exposure test of the crush check
            private HashSet<Vector3I> _occupancy;
            private int _occupancyVersion = -1;

            //Per-column surface cache
            private bool _columnsEnabled;
            private int _columnAxis;
            private Vector3D _columnDirection;
            private int _columnOriginA;
            private int _columnOriginB;
            private int _columnSizeA;
            private int _columnSizeB;
            private double _columnBaseRadius;
            private float[] _columnHeight;
            private float[] _columnFluid;
            private int[] _columnStamp;
            private int _columnStampId;

            public SweepJob()
            {
                RunAction = Run;
            }

            /// <summary>
            /// Drops the caches of a grid that left the water
            /// </summary>
            public void ReleaseCaches()
            {
                _occupancy = null;
                _occupancyVersion = -1;
                _columnHeight = null;
                _columnFluid = null;
                _columnStamp = null;
                _columnsEnabled = false;
            }

            private void Run()
            {
                try
                {
                    Acc.Reset();
                    AirtightDisplacement = 0;
                    AirtightCenter = Vector3D.Zero;
                    Events.Clear();
                    _effectEvents = 0;

                    SetupColumns();

                    BlockVolumeData[] volumes = Volumes;
                    int count = VolumeCount;

                    for (int i = 0; i < count; i++)
                    {
                        if ((i & 127) == 0 && Cancelled)
                            return;

                        BlockVolumeData volume = volumes[i];
                        if (volume.Removed)
                            continue;

                        ProcessBlock(volume);
                    }

                    List<Vector3I> cells = AirtightCells;
                    if (cells != null && cells.Count > 0)
                    {
                        float cellVolume = AirtightVolumeMultiplier;
                        float gridSize = GridSize;

                        for (int i = 0; i < cells.Count; i++)
                        {
                            if ((i & 127) == 0 && Cancelled)
                                return;

                            Vector3I cell = cells[i];
                            Vector3D waterLocal = Vector3D.Transform((Vector3D)cell * gridSize, ref GridToWater);

                            if (IsUnderwater(ref cell, ref waterLocal))
                            {
                                AirtightDisplacement += cellVolume;
                                AirtightCenter += (Vector3D)cell * cellVolume;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Failed = true;

                    if (_loggedSweepExceptions < MAX_LOGGED_SWEEP_EXCEPTIONS)
                    {
                        _loggedSweepExceptions++;
                        WaterUtils.WriteLog("Exception in grid buoyancy sweep: " + e);
                    }
                }
                finally
                {
                    Done = true;
                }
            }

            /// <summary>
            /// Picks the grid axis closest to the local up direction and sizes the per-column cache for the hull's footprint
            /// </summary>
            private void SetupColumns()
            {
                _columnsEnabled = false;
                _columnStampId++;

                Vector3D center = Vector3D.Transform((Vector3D)(GridMin + GridMax) * (0.5 * GridSize), ref GridToWater);
                double centerLength = center.Length();
                if (centerLength < 1e-6 || double.IsNaN(centerLength))
                    return;

                Vector3D up = center / centerLength;

                Vector3D axisX = Vector3D.Normalize(GridToWater.Right);
                Vector3D axisY = Vector3D.Normalize(GridToWater.Up);
                Vector3D axisZ = Vector3D.Normalize(GridToWater.Backward);

                double dx = Math.Abs(Vector3D.Dot(axisX, up));
                double dy = Math.Abs(Vector3D.Dot(axisY, up));
                double dz = Math.Abs(Vector3D.Dot(axisZ, up));

                int axis;
                Vector3D direction;
                double alignment;

                if (dx >= dy && dx >= dz)
                {
                    axis = 0;
                    direction = axisX;
                    alignment = dx;
                }
                else if (dy >= dz)
                {
                    axis = 1;
                    direction = axisY;
                    alignment = dy;
                }
                else
                {
                    axis = 2;
                    direction = axisZ;
                    alignment = dz;
                }

                if (alignment < COLUMN_MIN_ALIGNMENT)
                    return;

                int originA, originB, sizeA, sizeB;
                switch (axis)
                {
                    case 0:
                        originA = GridMin.Y; sizeA = GridMax.Y - GridMin.Y + 1;
                        originB = GridMin.Z; sizeB = GridMax.Z - GridMin.Z + 1;
                        break;
                    case 1:
                        originA = GridMin.X; sizeA = GridMax.X - GridMin.X + 1;
                        originB = GridMin.Z; sizeB = GridMax.Z - GridMin.Z + 1;
                        break;
                    default:
                        originA = GridMin.X; sizeA = GridMax.X - GridMin.X + 1;
                        originB = GridMin.Y; sizeB = GridMax.Y - GridMin.Y + 1;
                        break;
                }

                if (sizeA <= 0 || sizeB <= 0)
                    return;

                long cells = (long)sizeA * sizeB;
                if (cells > MAX_COLUMN_CELLS)
                    return;

                if (_columnStamp == null || _columnStamp.Length < cells)
                {
                    int capacity = (int)cells;
                    _columnHeight = new float[capacity];
                    _columnFluid = new float[capacity];
                    _columnStamp = new int[capacity];
                }

                _columnAxis = axis;
                _columnDirection = direction;
                _columnOriginA = originA;
                _columnOriginB = originB;
                _columnSizeA = sizeA;
                _columnSizeB = sizeB;
                _columnBaseRadius = Water.Radius;
                _columnsEnabled = true;
            }

            /// <summary>
            /// Surface distance from the planet center and fluid depth for a grid cell; shared by every cell of the same column.
            /// Returns false when the cell is outside the cached footprint (the caller then queries the water directly).
            /// </summary>
            private bool TryGetColumnSurface(ref Vector3I cell, ref Vector3D waterLocal, out double surfaceRadius, out double fluidDepth)
            {
                int a, b;
                switch (_columnAxis)
                {
                    case 0: a = cell.Y; b = cell.Z; break;
                    case 1: a = cell.X; b = cell.Z; break;
                    default: a = cell.X; b = cell.Y; break;
                }

                a -= _columnOriginA;
                b -= _columnOriginB;

                if ((uint)a >= (uint)_columnSizeA || (uint)b >= (uint)_columnSizeB)
                {
                    surfaceRadius = 0;
                    fluidDepth = 0;
                    return false;
                }

                int index = a * _columnSizeB + b;

                if (_columnStamp[index] != _columnStampId)
                    SampleColumn(index, ref waterLocal);

                surfaceRadius = _columnBaseRadius + _columnHeight[index];
                fluidDepth = _columnFluid[index];
                return true;
            }

            /// <summary>
            /// Evaluates the surface where this cell's column crosses the calm sea radius: the one point on the column that
            /// every partially submerged block of it is within a block of, whatever the hull's draft.
            /// </summary>
            private void SampleColumn(int index, ref Vector3D waterLocal)
            {
                Vector3D d = _columnDirection;
                double b = Vector3D.Dot(waterLocal, d);
                double c = waterLocal.LengthSquared() - _columnBaseRadius * _columnBaseRadius;
                double discriminant = b * b - c;

                Vector3D sample = waterLocal;
                if (discriminant >= 0)
                {
                    double s = Math.Sqrt(discriminant);
                    double t1 = -b + s;
                    double t2 = -b - s;
                    sample += d * (Math.Abs(t1) < Math.Abs(t2) ? t1 : t2);
                }

                double length = sample.Length();
                Vector3D normal = (length > 1e-9 && !double.IsNaN(length)) ? sample / length : Vector3D.Up;

                double fluidDepth;
                double radius = Water.GetSurfaceRadiusFromNormalLocal(ref normal, ref WaveModifier, out fluidDepth);

                _columnHeight[index] = (float)(radius - _columnBaseRadius);
                _columnFluid[index] = (float)fluidDepth;
                _columnStamp[index] = _columnStampId;
            }

            /// <summary>
            /// Same contract as <see cref="WaterComponent.GetDepthLocal"/>
            /// </summary>
            private double GetDepth(ref Vector3I cell, ref Vector3D waterLocal)
            {
                double surfaceRadius, fluidDepth;
                if (!_columnsEnabled || !TryGetColumnSurface(ref cell, ref waterLocal, out surfaceRadius, out fluidDepth))
                    return Water.GetDepthLocal(ref waterLocal, ref WaveModifier);

                double depth = waterLocal.Length() - surfaceRadius;

                if (fluidDepth > WaterComponent.DEPTH_EPSILON)
                {
                    if (depth < -fluidDepth)
                        return double.PositiveInfinity;

                    return depth;
                }

                return double.PositiveInfinity;
            }

            /// <summary>
            /// Same contract as <see cref="WaterComponent.IsUnderwaterLocal"/>
            /// </summary>
            private bool IsUnderwater(ref Vector3I cell, ref Vector3D waterLocal)
            {
                double surfaceRadius, fluidDepth;
                if (!_columnsEnabled || !TryGetColumnSurface(ref cell, ref waterLocal, out surfaceRadius, out fluidDepth))
                    return Water.IsUnderwaterLocal(ref waterLocal, ref WaveModifier);

                return fluidDepth > WaterComponent.DEPTH_EPSILON && waterLocal.LengthSquared() < surfaceRadius * surfaceRadius;
            }

            private Vector3 VelocityAtPoint(ref Vector3D worldPosition)
            {
                Vector3 offset = (Vector3)(worldPosition - CenterOfMassWorld);
                return Vector3.Cross(AngularVelocity, offset) + LinearVelocity + FluidVelocity;
            }

            private void AddStateEvent(IMyFunctionalBlock block, bool enabled)
            {
                Events.Add(new SweepEvent { Kind = SweepEventKind.SetEnabled, FunctionalBlock = block, Flag = enabled });
            }

            private void AddEffect(SweepEventKind kind, BlockVolumeData block, ref Vector3D position, Vector3 vector, float scalar)
            {
                if (kind != SweepEventKind.DamageEffectOff)
                {
                    if (_effectEvents >= MAX_EFFECT_EVENTS)
                        return;

                    _effectEvents++;
                }

                Events.Add(new SweepEvent { Kind = kind, Block = block, Position = position, Vector = vector, Scalar = scalar });
            }

            /// <summary>
            /// Processes a single block: displacement, effects, crush damage and functional state transitions
            /// </summary>
            private void ProcessBlock(BlockVolumeData volume)
            {
                IMySlimBlock slimBlock = volume.Block;
                float gridSize = GridSize;
                Vector3I cell = slimBlock.Position;

                Vector3D waterLocal = Vector3D.Transform((Vector3D)cell * gridSize, ref GridToWater);
                double blockDepth = GetDepth(ref cell, ref waterLocal);
                bool blockUnderwater = blockDepth < 0;

                if (blockUnderwater)
                {
                    bool crushable = DamageComponent != null && FluidPressure >= volume.Config.MaximumPressure;

                    if (ClientEffects)
                    {
                        Vector3D blockWorldPosition = Vector3D.Transform(waterLocal, ref WaterToWorld);
                        IMyCubeBlock fatBlock = slimBlock.FatBlock;

                        if (fatBlock != null && !fatBlock.IsFunctional)
                        {
                            if (!volume.Config.PlayDamageEffect)
                                AddEffect(SweepEventKind.DamageEffectOff, volume, ref blockWorldPosition, Vector3.Zero, 0);

                            if (MyUtils.GetRandomInt(300) == 0)
                                AddEffect(SweepEventKind.Bubble, volume, ref blockWorldPosition, Vector3.Zero, gridSize);
                        }

                        if (DrawWakes && Math.Abs(blockDepth) < gridSize)
                        {
                            Vector3 blockVelocity = VelocityAtPoint(ref blockWorldPosition);
                            Vector3 blockVerticalVelocity = Vector3.ProjectOnVector(ref blockVelocity, ref GravityDirection);
                            Vector3 blockHorizontalVelocity = blockVelocity - blockVerticalVelocity;

                            if (blockHorizontalVelocity.LengthSquared() > 100 && MyUtils.GetRandomInt(8 * RecalculateFrequency) == 0)
                                AddEffect(SweepEventKind.Wake, volume, ref blockWorldPosition, blockHorizontalVelocity, gridSize * (RecalculateFrequency + 1));
                        }

                        if (crushable && CanCrush(volume))
                        {
                            DamageComponent.DoCrushDamage(slimBlock, CrushDamagePerSweep);

                            if (MyUtils.GetRandomInt(0, 200) == 0)
                                AddEffect(SweepEventKind.Bubble, volume, ref blockWorldPosition, Vector3.Zero, gridSize);
                        }
                    }
                    else if (crushable && CanCrush(volume))
                    {
                        DamageComponent.DoCrushDamage(slimBlock, CrushDamagePerSweep);
                    }

                    if (SimulatePhysics)
                    {
                        Acc.MinExtent = Vector3.Min(Acc.MinExtent, cell);
                        Acc.MaxExtent = Vector3.Max(Acc.MaxExtent, cell);

                        double pointDisplacement = volume.Volume * MathHelper.Clamp(-blockDepth / gridSize, 0, 1) * slimBlock.BuildLevelRatio;

                        IMyCubeBlock fatBlock = slimBlock.FatBlock;
                        if (fatBlock != null && !fatBlock.MarkedForClose)
                        {
                            IMyGasTank gasTank = fatBlock as IMyGasTank;
                            if (gasTank != null)
                            {
                                pointDisplacement *= (1f - gasTank.FilledRatio);
                            }
                        }

                        Acc.Count++;
                        Acc.Displacement += pointDisplacement;
                        Acc.CenterSum += ((Vector3D)(slimBlock.Min + slimBlock.Max) / 2.0) * pointDisplacement;
                    }
                }

                volume.CurrentlyUnderwater = blockUnderwater;

                bool transition = volume.PreviousUnderwater != blockUnderwater;
                if (transition || volume.NeedsStateCheck)
                {
                    volume.PreviousUnderwater = blockUnderwater;
                    volume.NeedsStateCheck = false;

                    if (SimulatePhysics)
                    {
                        if (blockUnderwater)
                            OnBlockEnteredWater(volume, ref waterLocal, transition);
                        else
                            OnBlockExitedWater(volume, ref waterLocal, transition);
                    }
                }
            }

            private void OnBlockEnteredWater(BlockVolumeData volume, ref Vector3D waterLocal, bool transition)
            {
                IMySlimBlock slimBlock = volume.Block;

                IMyFunctionalBlock functionalBlock = slimBlock.FatBlock as IMyFunctionalBlock;
                if (functionalBlock != null)
                {
                    if (!volume.Config.FunctionalUnderWater || (FluidPressure > volume.Config.MaxFunctionalPressure))
                    {
                        if (functionalBlock.Enabled)
                        {
                            volume.CorrectState = true;
                            AddStateEvent(functionalBlock, false);
                        }
                    }
                    else if (volume.CorrectState != null)
                    {
                        AddStateEvent(functionalBlock, volume.CorrectState.Value);
                        volume.CorrectState = null;
                    }
                }

                if (!transition || !ImpactDamage)
                    return;

                Vector3D blockWorldPosition = Vector3D.Transform(waterLocal, ref WaterToWorld);
                Vector3 blockVelocity = VelocityAtPoint(ref blockWorldPosition);
                Vector3 blockVerticalVelocity = Vector3.ProjectOnVector(ref blockVelocity, ref GravityDirection);
                float blockVerticalSpeed = blockVerticalVelocity.Length();

                if (ClientEffects && DrawSplashes && blockVerticalSpeed > 5)
                    AddEffect(SweepEventKind.EnterSplash, volume, ref blockWorldPosition, Vector3.Zero, GridSize * (blockVerticalSpeed / 5f));

                if (DamageComponent != null && blockVerticalVelocity.IsValid() && blockVerticalSpeed > ImpactDamageSpeed)
                    DamageComponent.DoDamage(slimBlock, 50 * blockVerticalSpeed * WaterDensityMultiplier);
            }

            private void OnBlockExitedWater(BlockVolumeData volume, ref Vector3D waterLocal, bool transition)
            {
                IMySlimBlock slimBlock = volume.Block;

                IMyFunctionalBlock functionalBlock = slimBlock.FatBlock as IMyFunctionalBlock;
                if (functionalBlock != null)
                {
                    if (!volume.Config.FunctionalAboveWater)
                    {
                        if (functionalBlock.Enabled)
                        {
                            volume.CorrectState = true;
                            AddStateEvent(functionalBlock, false);
                        }
                    }
                    else if (volume.CorrectState != null)
                    {
                        AddStateEvent(functionalBlock, volume.CorrectState.Value);
                        volume.CorrectState = null;
                    }
                }

                if (!transition || !ClientEffects || !DrawSplashes)
                    return;

                Vector3D blockWorldPosition = Vector3D.Transform(waterLocal, ref WaterToWorld);
                Vector3 blockVelocity = VelocityAtPoint(ref blockWorldPosition);
                Vector3 blockVerticalVelocity = Vector3.ProjectOnVector(ref blockVelocity, ref GravityDirection);

                if (blockVerticalVelocity.LengthSquared() < 25)
                    return;

                AddEffect(SweepEventKind.ExitSplash, volume, ref blockWorldPosition, blockVelocity, 0);
            }

            /// <summary>
            /// Exposure test of the crush check against the sweep's own cube snapshot (the live grid may be edited on the main
            /// thread while the sweep runs)
            /// </summary>
            private bool CanCrush(BlockVolumeData volume)
            {
                if (_occupancyVersion != OccupancyVersion)
                    BuildOccupancy();

                IMySlimBlock block = volume.Block;
                bool airtightAtAll = volume.Config.IsPressurized;
                bool hasMissingNeighbor = false;

                HashSet<Vector3I> airtightSet = AirtightSet;
                HashSet<Vector3I> occupancy = _occupancy;
                Vector3I[] directions = Base6Directions.IntDirections;

                for (int i = 0; i < directions.Length; i++)
                {
                    Vector3I tempPosition = block.Position + directions[i];

                    if (!airtightAtAll && airtightSet != null && airtightSet.Contains(tempPosition))
                    {
                        airtightAtAll = true;
                        continue;
                    }

                    if (!hasMissingNeighbor && !occupancy.Contains(tempPosition))
                    {
                        hasMissingNeighbor = true;
                    }

                    if (airtightAtAll && hasMissingNeighbor)
                        return true;
                }

                return false;
            }

            private void BuildOccupancy()
            {
                HashSet<Vector3I> occupancy = _occupancy;
                if (occupancy == null)
                    occupancy = _occupancy = new HashSet<Vector3I>();
                else
                    occupancy.Clear();

                BlockVolumeData[] volumes = Volumes;
                int count = VolumeCount;

                for (int i = 0; i < count; i++)
                {
                    BlockVolumeData volume = volumes[i];
                    if (volume.Removed)
                        continue;

                    Vector3I min = volume.Block.Min;
                    Vector3I max = volume.Block.Max;

                    Vector3I cell;
                    for (cell.X = min.X; cell.X <= max.X; cell.X++)
                        for (cell.Y = min.Y; cell.Y <= max.Y; cell.Y++)
                            for (cell.Z = min.Z; cell.Z <= max.Z; cell.Z++)
                                occupancy.Add(cell);
                }

                _occupancyVersion = OccupancyVersion;
            }
        }

        /// <summary>
        /// Class for use in the BlockVolume's array, keeps things organized. Needs to be class to allow mutability
        /// </summary>
        public class BlockVolumeData
        {
            public BlockConfig Config;
            public bool CurrentlyUnderwater;
            public bool PreviousUnderwater;
            public bool? CorrectState;
            public IMySlimBlock Block;
            public double Volume;

            /// <summary>
            /// Set when the block leaves the grid so a sweep in progress skips it
            /// </summary>
            public volatile bool Removed;

            /// <summary>
            /// Set on a freshly added block: the next sweep applies the functional-state rules whether or not it sees a transition
            /// </summary>
            public bool NeedsStateCheck;

            public BlockVolumeData(IMySlimBlock block, BlockConfig config)
            {
                Config = config;
                Block = block;

                if (config.IsPressurized)
                    Volume = config.Volume * (block.CubeGrid.GridSizeEnum == MyCubeSize.Large ? WaterData.AirtightnessCoefficientLarge : WaterData.AirtightnessCoefficientSmall);
                else
                {
                    Volume = config.Volume * (block.CubeGrid.GridSizeEnum == MyCubeSize.Large ? WaterData.BuoyancyCoefficientLarge : WaterData.BuoyancyCoefficientSmall);

                    if (block.FatBlock == null)
                    {
                        Volume *= WaterData.BuoyancyCoefficientArmor;
                    }
                }
            }
        }

        private struct FunctionalBlockState
        {
            public IMyFunctionalBlock Block;
            public bool Enabled;
        }
    }
}
