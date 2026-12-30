// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;

namespace C3Presentation
{
    // Where this player was attacked off the screen of late, for the camera
    // key: the first press goes to the latest place, each further one to the
    // place before it, then round again.
    internal sealed class C3AttackPlaces
    {
        // Attacks this close, in world units, are one place.
        private const float Radius = 50f;
        // Game seconds a place is kept after its last attack.
        private const double KeepSeconds = 60;
        // Real seconds without a press after which the next starts anew.
        private const double RoundSeconds = 8;
        private const int Most = 6;

        private sealed class Place
        {
            public Vector3 Position;
            public double At;
            public bool Visited;
        }

        private readonly List<Place> places = new();
        private double pressedAt = double.NegativeInfinity;

        // Whether the attack is at a new place.
        public bool Record(Vector3 position, double now)
        {
            Forget(now);
            foreach (Place place in places)
            {
                float x = place.Position.x - position.x, z = place.Position.z - position.z;
                if (x * x + z * z > Radius * Radius) continue;
                place.Position = position;
                place.At = now;
                return false;
            }
            if (places.Count == Most)
            {
                Place oldest = places[0];
                foreach (Place place in places) if (place.At < oldest.At) oldest = place;
                places.Remove(oldest);
            }
            places.Add(new Place { Position = position, At = now });
            return true;
        }

        public bool Next(double now, double realNow, out Vector3 position)
        {
            Forget(now);
            if (realNow - pressedAt > RoundSeconds) StartRound();
            pressedAt = realNow;
            position = default;
            if (Latest() is not { } next)
            {
                StartRound();
                if (Latest() is not { } first) return false;
                next = first;
            }
            next.Visited = true;
            position = next.Position;
            return true;
        }

        public void Clear()
        {
            places.Clear();
            pressedAt = double.NegativeInfinity;
        }

        private Place? Latest()
        {
            Place? latest = null;
            foreach (Place place in places)
                if (!place.Visited && (latest == null || place.At >= latest.At)) latest = place;
            return latest;
        }

        private void StartRound()
        {
            foreach (Place place in places) place.Visited = false;
        }

        private void Forget(double now) => places.RemoveAll(place => now - place.At > KeepSeconds || place.At > now);
    }
}
