// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Replication;
using C3UI;
using C3World;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace C3Objects
{
    // The key that walks the player's barracks, stables and other buildings
    // that train an army while they train nothing: each press selects the
    // next and moves the camera there. The HUD shows how many there are.
    public partial class C3SelectionSystem
    {
        private ulong lastIdleProducer;
        private readonly System.Collections.Generic.Dictionary<C3NationUnitId, bool> armyTrainers = new();

        internal void SelectNextIdleProducer(Camera camera)
        {
            if (!localPlayers.TryGetSingleton(out C3LocalPlayer local) || !local.PrimarySlot.IsValid || local.IsSpectator) return;
            FindIdleProducers(local, out Entity picked, out ulong pickedId, out _);
            if (picked == Entity.Null)
            {
                lastIdleProducer = 0;
                UnitControl.Notify(UnitControl.Text.Key("ui.selection.no_idle_producers", "Every barracks is training troops."),
                    C3NotificationKind.Notice);
                return;
            }
            lastIdleProducer = pickedId;
            using var one = new NativeArray<Entity>(1, Allocator.Temp) { [0] = picked };
            ApplyViewerSelection(one, append: false);
            CenterSelection(camera);
        }

        // How many there are and the kind of the next; with none idle a busy
        // one's kind, and the default while the player has no such building.
        internal (int Count, C3NationUnitId Next) IdleProducers()
        {
            if (!localPlayers.TryGetSingleton(out C3LocalPlayer local) || !local.PrimarySlot.IsValid || local.IsSpectator) return default;
            int count = FindIdleProducers(local, out Entity next, out _, out Entity busy);
            Entity shown = next != Entity.Null ? next : busy;
            return (count, shown == Entity.Null ? default : C3WorldCatalogAccess.IdOf(EntityManager, shown));
        }

        // The next is the first built after the last one shown, or the first of all.
        private int FindIdleProducers(C3LocalPlayer local, out Entity picked, out ulong pickedId, out Entity busy)
        {
            using EntityQuery buildings = EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Building>(), ComponentType.ReadOnly<C3Selectable>(), ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<C3ConstructionSite>(),
                ComponentType.ReadOnly<C3ProductionReplicaState>(), ComponentType.ReadOnly<C3ProductionReplicaEntry>());
            using NativeArray<Entity> entities = buildings.ToEntityArray(Allocator.Temp);
            using NativeArray<WorldEntityOwner> owners = buildings.ToComponentDataArray<WorldEntityOwner>(Allocator.Temp);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            var economy = C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, local.PrimarySlot.Value);
            int count = 0;
            busy = Entity.Null;
            Entity next = Entity.Null, first = Entity.Null;
            ulong nextId = ulong.MaxValue, firstId = ulong.MaxValue;
            for (int index = 0; index < entities.Length; index++)
            {
                if (owners[index].SlotId != local.PrimarySlot) continue;
                Entity entity = entities[index];
                if (!TrainsArmy(catalogs, C3WorldCatalogAccess.IdOf(EntityManager, entity)) ||
                    EntityManager.GetComponentData<C3ConstructionSite>(entity).Status != C3ConstructionStatus.Complete ||
                    EntityManager.HasComponent<C3LifeState>(entity) && !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive ||
                    !EntityManager.GetComponentData<C3ProductionReplicaState>(entity).QueueVisible) continue;
                ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                // A building at work on an upgrade is not idle.
                if (Trains(entity) || economy != null && economy.Hosts.TryGetValue(id, out C3ResearchHostState host) && host.IsWorking)
                {
                    busy = entity;
                    continue;
                }
                count++;
                if (id < firstId) (first, firstId) = (entity, id);
                if (id > lastIdleProducer && id < nextId) (next, nextId) = (entity, id);
            }

            (picked, pickedId) = next != Entity.Null ? (next, nextId) : (first, firstId);
            return count;
        }

        private bool Trains(Entity entity)
        {
            foreach (C3ProductionReplicaEntry entry in EntityManager.GetBuffer<C3ProductionReplicaEntry>(entity, true))
                if (entry.Count > 0 || entry.Repeat) return true;
            return false;
        }

        // Barracks, stables, artillery depots: not a town centre with its
        // peasants, a mill with its fields, a church with its priests, a port
        // or a diplomatic centre.
        private bool TrainsArmy(C3WorldCatalogs catalogs, C3NationUnitId building)
        {
            if (!armyTrainers.TryGetValue(building, out bool trains))
                armyTrainers.Add(building, trains = FindsArmy(catalogs, building));
            return trains;
        }

        internal static bool FindsArmy(C3WorldCatalogs catalogs, C3NationUnitId building)
        {
            if (!catalogs.NationUnits.TryGet(building, out C3NationUnit? definition) || definition.Definition.Usage is
                    C3ObjectUsage.Center or C3ObjectUsage.Mill or C3ObjectUsage.Port or C3ObjectUsage.DiplomaticCenter ||
                !catalogs.Production.TryGetMenu(building, out var options)) return false;
            foreach (C3ProductionOption option in options)
                if (catalogs.NationUnits.TryGet(option.Product, out C3NationUnit? product) && !product.Definition.Gathering.HasValue &&
                    product.Definition.MovementClassification == C3GameplayMovementClassification.Mover &&
                    !Heals(product.Definition)) return true;
            return false;
        }

        private static bool Heals(C3GameplayDefinition unit)
        {
            foreach (C3WeaponMountDefinition weapon in unit.Combat.Weapons)
                if (weapon.Kind == C3WeaponKind.Heal) return true;
            return false;
        }
    }
}
