// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Rendering
{
    // Lowers the world's resolution while the GPU holds the frame back and
    // gives it back once the GPU has room again. A frame the processor holds
    // back keeps its picture: fewer pixels would not make it any sooner.
    internal sealed class C3AdaptiveResolution
    {
        private const float Step = 0.1f;
        private const double WindowSeconds = 1;
        private const int WindowFrames = 10;
        // A window is slow whose frames come this much late while the GPU
        // took this much of the time one frame has.
        private const double LateFrame = 1.06;
        private const double BusyGpu = 0.85;
        // And this much of the frame itself: under it the processor holds the
        // frame back, and the picture keeps its pixels.
        private const double BoundGpu = 0.85;
        private const int SlowWindows = 2;
        // A lower scale aims the GPU at this share of the frame's time, and a
        // step up must fit in it too: the gap to BusyGpu keeps the scale still.
        private const double RoomyGpu = 0.7;
        private const int RoomyWindows = 10;
        // A GPU with little to do clocks down and looks busy, so a quiet
        // while tries a step up all the same: later each time it fails.
        private const double FirstTrySeconds = 45;
        private const double LongestTrySeconds = 360;
        // A lower scale must gain this share of the frame's time, over so many
        // windows; else the scale is not what holds the frame, as where the
        // processor is about as late as the GPU, and the picture is given
        // back, for longer each time.
        private const double LeastGain = 0.05;
        private const int JudgedWindows = 2;
        private const double FirstUselessSeconds = 60;
        private const double LongestUselessSeconds = 480;

        private double windowStart = double.NaN, frameSum, gpuSum;
        private int frames, gpuFrames;
        private int slow, roomy;
        // The first window after a change still holds frames from before it.
        private bool settling;
        private double beforeLowering = double.NaN;
        private double slowFrames, judgedFrames;
        private int judged;
        private float scaleBefore = 1f;
        private double lowerAfter, tryAt = double.PositiveInfinity, trySeconds = FirstTrySeconds;
        private double uselessSeconds = FirstUselessSeconds;
        private bool trying;

        // The share of the resolution set in the settings.
        internal float Scale { get; private set; } = 1f;
        // The last whole window's means, for the log.
        internal double FrameMilliseconds { get; private set; }
        internal double GpuMilliseconds { get; private set; }

        internal void Reset()
        {
            Scale = 1f;
            slow = roomy = 0;
            settling = trying = false;
            beforeLowering = double.NaN;
            lowerAfter = 0;
            tryAt = double.PositiveInfinity;
            trySeconds = FirstTrySeconds;
            uselessSeconds = FirstUselessSeconds;
            Skip();
        }

        // Frames that say nothing of the match's cost came between: a pause,
        // another window in front, a loading screen.
        internal void Skip()
        {
            windowStart = double.NaN;
            frameSum = gpuSum = 0;
            frames = gpuFrames = 0;
        }

        // One frame and the GPU time read with it (0 where none came), of the
        // time a frame may take, and the lowest scale allowed. True as Scale
        // changes.
        internal bool Frame(double now, double milliseconds, double gpuMilliseconds, double target, float lowest)
        {
            if (double.IsNaN(windowStart)) windowStart = now;
            frameSum += milliseconds;
            frames++;
            if (gpuMilliseconds > 0)
            {
                gpuSum += gpuMilliseconds;
                gpuFrames++;
            }
            if (now - windowStart < WindowSeconds || frames < WindowFrames) return false;
            FrameMilliseconds = frameSum / frames;
            GpuMilliseconds = gpuFrames == 0 ? 0 : gpuSum / gpuFrames;
            bool measured = gpuFrames * 2 >= frames;
            Skip();
            if (settling)
            {
                settling = false;
                return false;
            }
            return measured && Window(now, target, lowest);
        }

        private bool Window(double now, double target, float lowest)
        {
            if (!double.IsNaN(beforeLowering))
            {
                judgedFrames += FrameMilliseconds;
                if (++judged < JudgedWindows) return false;
                double after = judgedFrames / judged;
                bool gained = after <= beforeLowering * (1 - LeastGain) || after <= target * LateFrame;
                beforeLowering = double.NaN;
                if (!gained)
                {
                    lowerAfter = now + uselessSeconds;
                    uselessSeconds = Math.Min(LongestUselessSeconds, uselessSeconds * 2);
                    return Set(scaleBefore, now);
                }
                uselessSeconds = FirstUselessSeconds;
            }

            if (FrameMilliseconds > target * LateFrame && GpuMilliseconds > target * BusyGpu
                && GpuMilliseconds > FrameMilliseconds * BoundGpu)
            {
                roomy = 0;
                slowFrames = slow == 0 ? FrameMilliseconds : slowFrames + FrameMilliseconds;
                if (++slow < SlowWindows || Scale <= lowest || now < lowerAfter) return false;
                if (trying) trySeconds = Math.Min(LongestTrySeconds, trySeconds * 2);
                trying = false;
                // The GPU's time follows the pixels, the scale squared.
                double fits = Scale * Math.Sqrt(target * RoomyGpu / GpuMilliseconds);
                float lower = Math.Max(lowest, Math.Min(Steps(fits), Rounded(Scale - Step)));
                scaleBefore = Scale;
                beforeLowering = slowFrames / slow;
                judgedFrames = judged = 0;
                return Set(lower, now);
            }

            slow = 0;
            if (Scale >= 1f) return false;
            float higher = Math.Min(1f, Rounded(Scale + Step));
            double cost = GpuMilliseconds * higher * higher / (Scale * Scale);
            // Where the processor makes the frame late, the GPU has all of
            // that frame to fill.
            roomy = cost <= Math.Max(target, FrameMilliseconds) * RoomyGpu ? roomy + 1 : 0;
            bool quiet = now >= tryAt;
            if (roomy < RoomyWindows && !quiet) return false;
            trying = roomy < RoomyWindows;
            return Set(higher, now);
        }

        private bool Set(float scale, double now)
        {
            slow = roomy = 0;
            tryAt = scale < 1f ? now + trySeconds : double.PositiveInfinity;
            if (scale == Scale) return false;
            Scale = scale;
            settling = true;
            return true;
        }

        private static float Rounded(double scale) => (float)(Math.Round(scale * 10) / 10);
        private static float Steps(double scale) => (float)(Math.Floor(scale * 10 + 0.001) / 10);
    }
}
