// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Catalogs;
using C3Gameplay;
using C3Objects;
using C3Replication;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Presentation
{
    // What each storage, mill and town centre takes in a second. The client
    // counts it itself: a worker whose load it saw goes empty beside a
    // building of its owner that takes the load, and the load is worth what
    // the server credits for it (C3SurfaceGatherDecisionSystem). Nothing of
    // it crosses the network, so recordings and older hosts show it too.
    public partial class C3ResourceIconSystem
    {
        // Food, wood and stone: what workers carry.
        internal const int CarriedKinds = 3;
        // Game seconds a rate is taken over: about two of a worker's rounds.
        internal const int IncomeWindow = 40;
        // A storage just seen divides by no less than this.
        internal const int ShortestIncomeWindow = 10;
        // How far from a building's drop-off point a load may vanish and
        // still count as brought in: the replica stands a little behind.
        private const float DeliveryReach = 6f;
        // Metres no building's anchor stands above its foot.
        private const float TallestBuilding = 25f;
        // Half a view, and the margin a column fades out in.
        private const float ViewReach = 1.6f;

        // What a building's definition says of it, by blob index.
        private struct BuildingTraits
        {
            public uint Accepted;
            public float2 DropOff;
            public bool TrainsArmy;
        }

        private struct Storage
        {
            public Entity Entity;
            public ulong Id;
            public uint Owner;
            public uint Accepted;
            public float2 DropOff;
            public float3 Position;
        }

        private struct Delivery
        {
            public Entity Worker;
            public uint Owner;
            public C3ResourceKind Kind;
            public float2 Position;
        }

        // A storage's intake by second, a ring of IncomeWindow, and its rate
        // in tenths a second.
        internal sealed class StorageIncome
        {
            private readonly int[] taken = new int[IncomeWindow * CarriedKinds];
            private readonly long since;
            private long second;

            public StorageIncome(long now) => since = second = now;

            public readonly int[] Tenths = new int[CarriedKinds];

            public void Take(C3ResourceKind kind, int amount) =>
                taken[(int)(second % IncomeWindow) * CarriedKinds + (int)kind] += amount;

            public void Advance(long now)
            {
                if (now <= second) return;
                for (long next = Math.Max(second + 1, now - IncomeWindow + 1); next <= now; next++)
                    Array.Clear(taken, (int)(next % IncomeWindow) * CarriedKinds, CarriedKinds);
                second = now;
                long over = Math.Clamp(now - since, ShortestIncomeWindow, IncomeWindow);
                for (int kind = 0; kind < CarriedKinds; kind++)
                {
                    long sum = 0;
                    for (int slot = 0; slot < IncomeWindow; slot++) sum += taken[slot * CarriedKinds + kind];
                    Tenths[kind] = (int)Math.Min(int.MaxValue, sum * 10 / over);
                }
            }
        }

        private EntityQuery carriers;
        private EntityQuery storageBuildings;
        private NativeArray<BuildingTraits> traits;
        private NativeList<Storage> storages;
        private NativeList<Delivery> deliveries;
        // The load each worker was last seen with, by its id.
        private NativeParallelHashMap<ulong, C3ResourceKind> loads;
        private readonly Dictionary<ulong, StorageIncome> incomes = new();
        private long incomeSecond;
        private uint incomeInspectable;
        private bool countIncome = true;

        private void CreateIncome()
        {
            carriers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform>()
                .WithPresent<C3SurfaceWorkerCargo>()
                .Build(this);
            carriers.SetChangedVersionFilter(ComponentType.ReadOnly<C3SurfaceWorkerCargo>());
            storageBuildings = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionSite, WorldEntityIdentity, WorldEntityOwner, LocalTransform, C3NationUnitIndex>()
                .Build(this);
            storages = new NativeList<Storage>(Allocator.Persistent);
            deliveries = new NativeList<Delivery>(Allocator.Persistent);
            loads = new NativeParallelHashMap<ulong, C3ResourceKind>(256, Allocator.Persistent);
        }

        private void DestroyIncome()
        {
            if (traits.IsCreated) traits.Dispose();
            storages.Dispose();
            deliveries.Dispose();
            loads.Dispose();
        }

        private void ReadTraits(C3WorldCatalogs catalogs)
        {
            if (traits.IsCreated) return;
            traits = new NativeArray<BuildingTraits>(catalogs.NationUnits.Count, Allocator.Persistent);
            for (int index = 0; index < traits.Length; index++)
            {
                C3NationUnit unit = catalogs.NationUnits.DefinitionAt(index);
                if (!unit.Definition.Building) continue;
                uint accepted = 0;
                foreach (C3ResourceKind kind in unit.Definition.Accepts)
                    if ((int)kind < CarriedKinds) accepted |= 1u << (int)kind;
                float2 dropOff = default;
                if (accepted != 0) catalogs.Objects.TryGetResourcePoint(unit.Id.ObjectSid.ToString(), out dropOff);
                traits[index] = new BuildingTraits
                {
                    Accepted = accepted, DropOff = dropOff, TrainsArmy = C3SelectionSystem.FindsArmy(catalogs, unit.Id)
                };
            }
        }

        // Every frame unless the player turned the income off: the rates are
        // ready the moment the badge key goes down.
        private void UpdateIncome()
        {
            if (!countIncome)
            {
                if (!storages.IsEmpty) storages.Clear();
                if (loads.Count() != 0) loads.Clear();
                if (incomes.Count != 0) incomes.Clear();
                return;
            }
            if (!C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? catalogs) ||
                !SystemAPI.TryGetSingleton(out C3ReplicaClock clock) || clock.TicksPerSecond == 0) return;
            ReadTraits(catalogs);
            long second = Math.Max(0L, (long)(clock.EstimatedServerTick / clock.TicksPerSecond));
            // A recording wound back starts over.
            if (second < incomeSecond)
            {
                incomes.Clear();
                loads.Clear();
            }
            bool stepped = second != incomeSecond;
            incomeSecond = second;
            deliveries.Clear();
            new CollectDeliveriesJob { Loads = loads, Deliveries = deliveries }.Run(carriers);
            // The list holds between deliveries: a building finished or lost
            // shows within the second.
            if (deliveries.IsEmpty && !stepped && inspectable == incomeInspectable) return;
            incomeInspectable = inspectable;
            storages.Clear();
            new CollectStoragesJob
            {
                Inspectable = inspectable, Traits = traits, Turns = GetComponentLookup<C3BuildingTurn>(true),
                Storages = storages
            }.Run(storageBuildings);
            foreach (Storage storage in storages)
            {
                if (!incomes.TryGetValue(storage.Id, out StorageIncome? income))
                    incomes.Add(storage.Id, income = new StorageIncome(second));
                income.Advance(second);
            }
            C3GatheringRules gathering = catalogs.Rules.Gathering;
            int usual = catalogs.Research.ResearchEfficiencyDefaultPercent;
            foreach (Delivery delivery in deliveries)
            {
                ulong nearest = 0;
                float best = DeliveryReach * DeliveryReach;
                foreach (Storage storage in storages)
                {
                    if (storage.Owner != delivery.Owner || (storage.Accepted & (1u << (int)delivery.Kind)) == 0) continue;
                    float distance = math.distancesq(storage.DropOff, delivery.Position);
                    if (distance >= best) continue;
                    best = distance;
                    nearest = storage.Id;
                }
                if (nearest == 0) continue;
                int efficiency = C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, delivery.Owner) is { } economy
                    ? economy.Player.ResourceEfficiency(
                        C3WorldCatalogAccess.IdOf(EntityManager, delivery.Worker).NationSid.ToString(), delivery.Kind, usual)
                    : usual;
                incomes[nearest].Take(delivery.Kind, gathering.Of(delivery.Kind).Portion * efficiency / 100);
            }
        }

        private void AddIncome(UnityEngine.Camera camera, C3ClientFogView fogView)
        {
            foreach (Storage storage in storages)
            {
                if (!NearView(storage.Position, look.Matrix) || !Shows(showIncome, storage.Entity, storage.Id) ||
                    !Column(storage.Entity, storage.Id, camera, fogView, out int column)) continue;
                int[] tenths = incomes[storage.Id].Tenths;
                huds[column] = huds[column].WithIncome(Of(0), Of(1), Of(2));

                int Of(int kind) => (storage.Accepted & (1u << kind)) != 0 ? tenths[kind] : -1;
            }
        }

        // The camera as the columns read it, once a frame: asking the camera
        // itself for every building costs more than the rest of its column.
        private readonly struct CameraView
        {
            public readonly float4x4 Matrix;
            public readonly float3 Position;
            public readonly float3 Right;
            public readonly float2 Origin;
            public readonly float2 Pixels;

            public CameraView(UnityEngine.Camera camera)
            {
                Matrix = camera.projectionMatrix * camera.worldToCameraMatrix;
                Position = camera.transform.position;
                Right = camera.transform.right;
                UnityEngine.Rect rect = camera.pixelRect;
                Origin = rect.position;
                Pixels = new float2(camera.pixelWidth, camera.pixelHeight);
            }

            // Camera.WorldToScreenPoint.
            public float3 Screen(float3 position)
            {
                float4 clip = math.mul(Matrix, new float4(position, 1f));
                return new float3(Origin + (clip.xy / clip.w * .5f + .5f) * Pixels, clip.w);
            }
        }

        private CameraView look;

        // Whether a building's column may reach into the view: it stands on
        // the building's foot, its anchor or anything between. Column settles
        // it to the pixel.
        private static bool NearView(float3 position, in float4x4 view)
        {
            float4 foot = math.mul(view, new float4(position, 1f));
            float4 top = foot + view.c1 * TallestBuilding;
            if (foot.w <= 0f || top.w <= 0f) return foot.w > 0f || top.w > 0f;
            float2 a = foot.xy / foot.w, b = top.xy / top.w;
            return math.all(math.max(a, b) >= -ViewReach) && math.all(math.min(a, b) <= ViewReach);
        }

        [BurstCompile]
        [WithPresent(typeof(C3SurfaceWorkerCargo))]
        private partial struct CollectDeliveriesJob : IJobEntity
        {
            public NativeParallelHashMap<ulong, C3ResourceKind> Loads;
            public NativeList<Delivery> Deliveries;

            private void Execute(Entity entity, in C3SurfaceWorkerCargo cargo, in WorldEntityIdentity identity,
                in WorldEntityOwner owner, in LocalTransform transform)
            {
                ulong id = identity.Id.Value;
                if (cargo.Hits > 0)
                {
                    Loads[id] = cargo.Kind;
                    return;
                }
                if (!Loads.TryGetValue(id, out C3ResourceKind kind)) return;
                Loads.Remove(id);
                Deliveries.Add(new Delivery
                {
                    Worker = entity, Owner = owner.SlotId.Value, Kind = kind, Position = transform.Position.xz
                });
            }
        }

        [BurstCompile]
        private partial struct CollectStoragesJob : IJobEntity
        {
            public uint Inspectable;
            [ReadOnly] public NativeArray<BuildingTraits> Traits;
            [ReadOnly] public ComponentLookup<C3BuildingTurn> Turns;
            public NativeList<Storage> Storages;

            private void Execute(Entity entity, in C3ConstructionSite site, in WorldEntityIdentity identity,
                in WorldEntityOwner owner, in LocalTransform transform, in C3NationUnitIndex type)
            {
                if (!type.IsResolved || site.Status != C3ConstructionStatus.Complete) return;
                BuildingTraits building = Traits[type.BlobArrayIndex - 1];
                if (building.Accepted == 0 || !Inspects(Inspectable, owner.SlotId.Value)) return;
                int quarters = Turns.TryGetComponent(entity, out C3BuildingTurn turn) ? turn.Quarters : 0;
                Storages.Add(new Storage
                {
                    Entity = entity, Id = identity.Id.Value, Owner = owner.SlotId.Value, Accepted = building.Accepted,
                    Position = transform.Position, DropOff = transform.Position.xz + C3BuildingTurn.Turn(building.DropOff, quarters)
                });
            }
        }
    }
}
