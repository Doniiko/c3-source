// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    [UpdateAfter(typeof(C3CombatDamageResolutionSystem))]
    [UpdateAfter(typeof(C3CombatCaptureSystem))]
    public partial class C3MineSystem : SystemBase
    {
        private readonly C3WorldEntityLookup entitiesById = new();
        private NativeParallelHashSet<Entity> busyMines;
        private readonly Dictionary<uint, long> goldIncomeByPlayer = new();
        private readonly Dictionary<uint, long> ironIncomeByPlayer = new();
        private readonly Dictionary<uint, long> coalIncomeByPlayer = new();
        private EntityQuery identities;
        private EntityQuery mines;
        private EntityQuery reservations;
        private EntityQuery corridors;
        private EntityQuery admissionMines;
        private EntityQuery ledgers;
        private EntityQuery definitionCatalogs;

        protected override void OnCreate()
        {
            busyMines = new NativeParallelHashSet<Entity>(64, Allocator.Persistent);
            identities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity>()
                .WithAny<C3Unit, C3MineRuntime>()
                .Build(this);
            mines = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform,
                    C3MineRuntime, C3MineExitPoint, C3MineOccupant,
                    C3MineReservedWorker>()
                .WithAll<C3MineExitRequest, C3ConstructionSite, C3LifeState>()
                .Build(this);
            admissionMines = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MineRuntime, C3MineAdmissionRequest>()
                .Build(this);
            reservations = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3MineReservation,
                    C3UnitOrder, C3UnitActivity, C3LifeState>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            corridors = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3MineCorridor, C3UnitActivity,
                    C3NavigationGoal, C3LifeState>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            ledgers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PlayerResourceLedger,
                    C3ResourceDeliveryRequest>()
                .Build(this);
            definitionCatalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
        }

        protected override void OnDestroy()
        {
            entitiesById.Dispose();
            busyMines.Dispose();
            goldIncomeByPlayer.Clear();
            ironIncomeByPlayer.Clear();
            coalIncomeByPlayer.Clear();
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            bool hasWorkerWork = HasMineWorkerWork();
            if (hasWorkerWork)
            {
                SynchronizeEntityIndex();
                ProcessAdmissionRequests();
                HandleDestroyedMines(clock.Tick);
                CleanupReservations();
                CleanupOccupants();
                AdvanceCorridors(clock.Tick);
                AdvanceEntryApproaches();
                QueueRequiredExits();
                ProcessExits(clock);
            }

            AccumulateProduction(clock);
            MarkChangedMines(clock.Tick);
        }

        private bool HasMineWorkerWork()
        {
            using NativeArray<Entity> admissionEntities = admissionMines
                .ToEntityArray(Allocator.Temp);
            foreach (Entity mine in admissionEntities)
            {
                if (EntityManager.GetBuffer<C3MineAdmissionRequest>(mine)
                    .Length > 0)
                {
                    return true;
                }
            }

            if (!reservations.IsEmpty || !corridors.IsEmpty)
            {
                return true;
            }

            using NativeArray<Entity> mineEntities = mines.ToEntityArray(
                Allocator.Temp);
            foreach (Entity mine in mineEntities)
            {
                C3MineRuntime runtime = EntityManager.GetComponentData<
                    C3MineRuntime>(mine);
                if ((!EntityManager.GetComponentData<C3LifeState>(mine).IsAlive &&
                     runtime.DestructionHandled == 0) ||
                    EntityManager.GetBuffer<C3MineOccupant>(mine).Length != 0 ||
                    EntityManager.GetBuffer<C3MineReservedWorker>(mine).Length !=
                        0 ||
                    EntityManager.GetBuffer<C3MineExitRequest>(mine).Length != 0)
                {
                    return true;
                }
            }

            return false;
        }

        // A mine that just emptied replicates once more, so its last
        // occupant or reservation leaves the replica too.
        private void MarkChangedMines(ulong tick)
        {
            mines.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRW<C3ConstructionReplication>();
            new MarkChangedMinesJob
            {
                Entities = GetEntityTypeHandle(),
                Occupants = GetBufferTypeHandle<C3MineOccupant>(true),
                Reserved = GetBufferTypeHandle<C3MineReservedWorker>(true),
                Exits = GetBufferTypeHandle<C3MineExitRequest>(true),
                Replication = GetComponentTypeHandle<C3ConstructionReplication>(),
                Busy = busyMines
            }.Run(mines);
        }

        [BurstCompile]
        private struct MarkChangedMinesJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<C3MineOccupant> Occupants;
            [ReadOnly] public BufferTypeHandle<C3MineReservedWorker> Reserved;
            [ReadOnly] public BufferTypeHandle<C3MineExitRequest> Exits;
            public ComponentTypeHandle<C3ConstructionReplication> Replication;
            public NativeParallelHashSet<Entity> Busy;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!chunk.Has(ref Replication)) return;
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                BufferAccessor<C3MineOccupant> occupants = chunk.GetBufferAccessor(ref Occupants);
                BufferAccessor<C3MineReservedWorker> reserved = chunk.GetBufferAccessor(ref Reserved);
                BufferAccessor<C3MineExitRequest> exits = chunk.GetBufferAccessor(ref Exits);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    if (occupants[index].Length == 0 && reserved[index].Length == 0 && exits[index].Length == 0)
                    {
                        if (!Busy.Remove(entities[index])) continue;
                    }
                    else
                    {
                        Busy.Add(entities[index]);
                    }
                    chunk.SetComponentEnabled(ref Replication, index, true);
                }
            }
        }

        // The mines a pass has something to do at, in query order.
        private NativeList<Entity> MinesWithWork(bool exits)
        {
            mines.CompleteDependency();
            var result = new NativeList<Entity>(mines.CalculateEntityCount(), Allocator.TempJob);
            new CollectMines
            {
                Entities = GetEntityTypeHandle(),
                Life = GetComponentTypeHandle<C3LifeState>(true),
                Runtime = GetComponentTypeHandle<C3MineRuntime>(true),
                Requests = GetBufferTypeHandle<C3MineExitRequest>(true),
                Exits = exits,
                Result = result
            }.Run(mines);
            return result;
        }

        [BurstCompile]
        private struct CollectMines : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Life;
            [ReadOnly] public ComponentTypeHandle<C3MineRuntime> Runtime;
            [ReadOnly] public BufferTypeHandle<C3MineExitRequest> Requests;
            public bool Exits;
            public NativeList<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3LifeState> life = chunk.GetNativeArray(ref Life);
                NativeArray<C3MineRuntime> runtime = chunk.GetNativeArray(ref Runtime);
                BufferAccessor<C3MineExitRequest> requests = chunk.GetBufferAccessor(ref Requests);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (Exits ? requests[index].Length != 0
                        : !life[index].IsAlive && runtime[index].DestructionHandled == 0)
                        Result.AddNoResize(entities[index]);
            }
        }

        // A mine whose death is due this tick lets nobody in or out: it
        // falls with its workers where they are.
        private bool Stands(Entity mine) =>
            EntityManager.GetComponentData<C3LifeState>(mine).IsAlive &&
            (!EntityManager.HasBuffer<C3LifeRequest>(mine) || EntityManager.GetBuffer<C3LifeRequest>(mine).IsEmpty);

        private void SynchronizeEntityIndex()
        {
            entitiesById.Synchronize(EntityManager, identities);
        }
    }
}
