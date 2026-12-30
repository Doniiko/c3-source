// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3Gameplay
{
    // World entity IDs are immutable. Keep query membership separately so
    // structural moves do not reread every ID or rebuild the managed lookup.
    internal sealed class C3WorldEntityLookup : IDisposable
    {
        private readonly Dictionary<ulong, Entity> entitiesById = new();
        private NativeParallelHashMap<ulong, Entity> nativeEntitiesById = new(1, Allocator.Persistent);
        private NativeParallelHashMap<Entity, ulong> members = new(1, Allocator.Persistent);
        private NativeList<Entity> removed = new(Allocator.Persistent);
        private NativeList<Entity> added = new(Allocator.Persistent);
        private ulong indexedMembership;
        // The world's entity order at the last check: membership cannot have
        // changed while it stays the same, so a command naming many entities
        // reads the query's chunks once, not once an entity.
        private int checkedOrder;
        // Just before the last synchronization: chunks whose entities have
        // not changed since then hold nobody new.
        private uint orderBefore;
        private bool initialized;

        public Entity this[ulong id] => entitiesById[id];

        public bool IsInitialized => initialized;

        public NativeParallelHashMap<ulong, Entity>.ReadOnly Native => nativeEntitiesById.AsReadOnly();

        public Dictionary<ulong, Entity>.Enumerator GetEnumerator() => entitiesById.GetEnumerator();

        public bool TryGetValue(ulong id, out Entity entity) => entitiesById.TryGetValue(id, out entity);

        public void Synchronize(EntityManager manager, EntityQuery query)
        {
            int order = manager.EntityOrderVersion;
            if (initialized && order == checkedOrder) return;
            ulong membership = C3UnitWorkQuery.MembershipSignature(query);
            checkedOrder = order;
            if (initialized && membership == indexedMembership) return;

            query.CompleteDependency();
            int count = query.CalculateEntityCount();
            FindAdded(manager, query, count, initialized ? orderBefore : 0);
            // Every member of the query is one of members or added, so equal
            // counts mean nobody left it.
            if (members.Count() + added.Length != count)
            {
                RemoveGone(query);
                // Chunks moved in whole may keep the order they came with.
                if (members.Count() + added.Length != count) FindAdded(manager, query, count, 0);
            }
            // Doubling: an exact fit rehashes the whole map at every spawn.
            if (members.Capacity < count) members.Capacity = math.max(count, members.Capacity * 2);
            if (nativeEntitiesById.Capacity < count) nativeEntitiesById.Capacity = math.max(count, nativeEntitiesById.Capacity * 2);
            foreach (Entity entity in added)
            {
                ulong id = manager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                members.Add(entity, id);
                entitiesById[id] = entity;
                nativeEntitiesById[id] = entity;
            }
            indexedMembership = membership;
            orderBefore = manager.GlobalSystemVersion - 1;
            initialized = true;
        }

        // orderVersion: chunks unchanged since it are passed over; 0 reads all.
        private void FindAdded(EntityManager manager, EntityQuery query, int count, uint orderVersion)
        {
            added.Clear();
            added.Capacity = math.max(added.Capacity, count);
            new FindAddedEntities
            {
                Members = members,
                Added = added,
                Entities = manager.GetEntityTypeHandle(),
                OrderVersion = orderVersion
            }.Run(query);
        }

        private void RemoveGone(EntityQuery query)
        {
            removed.Clear();
            removed.Capacity = math.max(removed.Capacity, members.Count());
            new FindRemovedEntities { Members = members, Mask = query.GetEntityQueryMask(), Removed = removed }.Run();
            foreach (Entity entity in removed)
            {
                ulong id = members[entity];
                if (entitiesById.TryGetValue(id, out Entity indexed) && indexed == entity)
                {
                    entitiesById.Remove(id);
                    nativeEntitiesById.Remove(id);
                }
                members.Remove(entity);
            }
        }

        public void Dispose()
        {
            entitiesById.Clear();
            nativeEntitiesById.Dispose();
            members.Dispose();
            removed.Dispose();
            added.Dispose();
        }

        [BurstCompile]
        private struct FindRemovedEntities : IJob
        {
            [ReadOnly] public NativeParallelHashMap<Entity, ulong> Members;
            public EntityQueryMask Mask;
            public NativeList<Entity> Removed;

            public void Execute()
            {
                foreach (var member in Members)
                    if (!Mask.MatchesIgnoreFilter(member.Key)) Removed.AddNoResize(member.Key);
            }
        }

        [BurstCompile]
        private struct FindAddedEntities : IJobChunk
        {
            [ReadOnly] public NativeParallelHashMap<Entity, ulong> Members;
            public NativeList<Entity> Added;
            [ReadOnly] public EntityTypeHandle Entities;
            public uint OrderVersion;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (OrderVersion != 0 && !chunk.DidOrderChange(OrderVersion)) return;
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    Entity entity = entities[index];
                    if (!Members.ContainsKey(entity)) Added.AddNoResize(entity);
                }
            }
        }
    }
}
