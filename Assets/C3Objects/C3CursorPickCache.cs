// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Presentation;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace C3Objects
{
    // A hover pick runs every frame; it is redone only when the cursor, the
    // camera or the objects under the cursor that fog shows change, the hit's
    // priority changes, or the caller's state stamp changes or it marks the
    // cache stale (diplomacy and selection change the cursor priorities).
    // Otherwise the last hit stands while it exists. Fog decides what may be
    // picked, so the objects under the cursor are compared as fog shows them:
    // one walking into fog, or fog closing over it, drops the pick at once.
    // A caller that only draws the hover passes the time: the spatial index of
    // every unit is then brought up to date some times a second, not on every
    // frame. An order's own pick passes none and always sees the units as they are.
    internal sealed class C3CursorPickCache
    {
        private HashSet<Entity> candidates = new();
        private HashSet<Entity> previous = new();
        private readonly List<Entity> hidden = new();
        private readonly List<Entity> picked = new();
        private Vector2 pointer;
        private Matrix4x4 view, projection;
        private Rect rect;
        private Entity hit;
        private float hitPriority;
        private int stamp, indexChanges, fogChanges;
        private const double RefreshSeconds = 0.05;
        private double refreshAt;
        private bool valid;

        public void Invalidate() => valid = false;

        public Entity Pick(C3SelectionPicker picker, EntityManager entityManager, EntityQuery query, Camera camera,
            Vector2 pointer, C3PickTargets targets, Func<Entity, float>? cursorPriority, int stamp = 0,
            double hoverTime = double.NaN)
        {
            bool still = valid && stamp == this.stamp && pointer == this.pointer && camera.pixelRect == rect &&
                camera.worldToCameraMatrix == view && camera.projectionMatrix == projection &&
                (hit == Entity.Null || entityManager.HasComponent<LocalTransform>(hit) &&
                    (cursorPriority == null || cursorPriority(hit) == hitPriority));
            var index = entityManager.World.GetOrCreateSystemManaged<C3SelectionSpatialIndexSystem>();
            if (!(hoverTime < refreshAt))
            {
                index.Refresh();
                refreshAt = hoverTime + RefreshSeconds;
            }
            // Between refreshes only fog can take the hit away.
            else if (still && (hit == Entity.Null || picker.IsShown(entityManager, hit))) return hit;
            int fog = entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Changes ?? 0;
            // An untouched index under an unchanged fog returns the same candidates.
            if (still && index.Changes == indexChanges && fog == fogChanges) return hit;
            indexChanges = index.Changes;
            fogChanges = fog;
            picker.CollectUnderCursor(entityManager, camera, pointer, candidates, refreshed: true);
            hidden.Clear();
            foreach (Entity candidate in candidates)
                // The index may still hold what despawned since its last refresh.
                if (!entityManager.HasComponent<LocalTransform>(candidate) ||
                    !picker.IsShown(entityManager, candidate)) hidden.Add(candidate);
            foreach (Entity candidate in hidden) candidates.Remove(candidate);
            if (still && candidates.SetEquals(previous)) return hit;

            picked.Clear();
            picker.PickUnderCursor(entityManager, query, camera, pointer, targets, picked, cursorPriority,
                collected: candidates);
            hit = picked.Count == 0 ? Entity.Null : picked[0];
            hitPriority = hit != Entity.Null && cursorPriority != null ? cursorPriority(hit) : 0f;
            this.stamp = stamp;
            (this.pointer, rect, view, projection) =
                (pointer, camera.pixelRect, camera.worldToCameraMatrix, camera.projectionMatrix);
            (previous, candidates) = (candidates, previous);
            valid = true;
            return hit;
        }
    }
}
