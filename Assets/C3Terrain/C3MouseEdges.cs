// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;

namespace C3Terrain
{
    // Where the mouse was as its buttons went down and up. The position read
    // in a frame is its last one: in a long frame the hand has moved on by
    // then and the click would land beside what it was aimed at, and one long
    // frame may hold the end of a press and the start of the next.
    public sealed class C3MouseEdges : IDisposable
    {
        public readonly struct Edge
        {
            public Edge(bool down, Vector2 position)
            {
                Down = down;
                Position = position;
            }

            public bool Down { get; }
            public Vector2 Position { get; }
        }

        private readonly List<(int Device, MouseButton Button, Edge Edge)> recorded = new();
        private readonly List<Edge> left = new();
        private readonly List<Edge> right = new();
        private int frame = -1;
        private bool listening;

        // Listens from the first question on: a process without a player's
        // mouse never asks.
        private void Listen()
        {
            if (listening) return;
            listening = true;
            InputSystem.onEvent += Record;
        }

        public void Dispose()
        {
            if (!listening) return;
            listening = false;
            InputSystem.onEvent -= Record;
        }

        // Before the event reaches the mouse: its buttons still read as they were.
        private void Record(InputEventPtr eventPtr, InputDevice device)
        {
            if (device is not Mouse mouse || eventPtr.handled ||
                !(eventPtr.IsA<StateEvent>() || eventPtr.IsA<DeltaStateEvent>())) return;
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                recorded.Clear();
            }

            Record(eventPtr, mouse, mouse.leftButton, MouseButton.Left);
            Record(eventPtr, mouse, mouse.rightButton, MouseButton.Right);
        }

        private void Record(InputEventPtr eventPtr, Mouse mouse, ButtonControl control, MouseButton button)
        {
            if (!control.ReadValueFromEvent(eventPtr, out float value)) return;
            bool down = control.IsValueConsideredPressed(value);
            if (down == control.isPressed) return;
            if (!mouse.position.ReadValueFromEvent(eventPtr, out Vector2 position)) position = mouse.position.ReadValue();
            recorded.Add((mouse.deviceId, button, new Edge(down, position)));
        }

        // The left or right button's presses and releases of this frame, in
        // order. One the events did not tell is where the mouse is now.
        public IReadOnlyList<Edge> Of(Mouse mouse, MouseButton button)
        {
            Listen();
            List<Edge> edges = button == MouseButton.Right ? right : left;
            ButtonControl control = button == MouseButton.Right ? mouse.rightButton : mouse.leftButton;
            edges.Clear();
            bool pressed = control.wasPressedThisFrame, released = control.wasReleasedThisFrame, held = control.isPressed;
            if (!pressed && !released) return edges;
            bool down = false, up = false;
            if (frame == Time.frameCount)
                foreach (var (device, its, edge) in recorded)
                {
                    if (device != mouse.deviceId || its != button) continue;
                    edges.Add(edge);
                    down |= edge.Down;
                    up |= !edge.Down;
                }
            if (down == pressed && up == released && edges[^1].Down == held) return edges;

            Vector2 now = mouse.position.ReadValue();
            edges.Clear();
            if (released && held) edges.Add(new Edge(false, now));
            if (pressed) edges.Add(new Edge(true, now));
            if (released && !held) edges.Add(new Edge(false, now));
            return edges;
        }

        // Where the button last went down this frame, else where the mouse is.
        public Vector2 Press(Mouse mouse, MouseButton button)
        {
            IReadOnlyList<Edge> edges = Of(mouse, button);
            for (int index = edges.Count - 1; index >= 0; index--)
                if (edges[index].Down) return edges[index].Position;
            return mouse.position.ReadValue();
        }

        // Where the button last went down or up this frame, else where the mouse is.
        public Vector2 Point(Mouse mouse, MouseButton button) =>
            Of(mouse, button) is { Count: > 0 } edges ? edges[^1].Position : mouse.position.ReadValue();
    }
}
