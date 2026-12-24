using System;
using Potato;

internal sealed partial class VirtualFixture
{
    static void Residents44(VirtualFloorStore s, bool prime)
    {
        foreach (int id in new[] {0,1,2,3,4,5,6,7,8,9,4137,4138})
        {
            s.ReadSample(id, 0, out var cached, out _);
            s.Read(id, out var raw);
            Check(cached.Equals(raw) && (prime || id == 0 || raw.EntryTime > 0), "resident " + id);
        }
    }

    static void Sync44(VirtualFloorStore s, EditorClock clock)
    {
        foreach (bool world in new[] {false,true})
        {
            s.SetGameWorld(world);
            s.ReadSample(4138, 0, out var portal, out _);
            Check(portal.IsPortal == world && portal.EntryTime == 308.40000303841759, $"portal {portal.EntryTime:R}");
        }
        foreach (int ticks in new[] {4,1,4})
        {
            s.RewindAngle(ticks);
            s.ReadSample(0, 0, out var first, out _);
            Check(first.AngleLength == (ticks - 1) * Math.PI +
                scrMisc.GetAngleMoved(first.EntryAngle, first.ExitAngle, !first.CCW), "countdown");
        }
        s.Read(0, out var prior);
        double a = MathF.PI * (.5f - 4), b = a, x = a + prior.AngleLength, y = x;
        double last = 0, reference = 0;
        int pauses = 0;
        for (int id = 1; id < s.Count; id++)
        {
            s.Read(id, out var raw);
            s.ReadSample(id, 0, out var f, out _);
            Check(f.Equals(raw), "landing sample");
            StockHit(a, (float)x, prior.Speed, !prior.CCW, clock.Crotchet, prior, raw, ref reference, out a, out x);
            VirtualGameplayStep.StepHit(b, (float)y, prior.Speed, !prior.CCW, clock.Crotchet, prior, f, ref last, out b, out y);
            Check(last == reference && a == b && x == y, "landing " + id);
            if (id == 2) Check(b == 6.2831852436065674, $"snap {b:R}");
            if (id == 1118) Check(f.EntryTime == 94.950000610226084, $"1118 {f.EntryTime:R}");
            if (f.ExtraBeats > 0)
            {
                // Native HandlePause resets the inputs to the following landing.
                pauses++;
                s.Read(id + 1, out var next);
                int sign = f.CCW ? -1 : 1;
                reference = last = f.EntryTime;
                x = y = next.EntryAngle - Math.PI * sign;
                a = b = x - Math.PI * (f.ExtraBeats + 1f) * sign + (Math.PI - f.AngleLength) * sign;
            }
            prior = f;
        }
        Check(pauses == 8, "pause count");
        Console.WriteLine("4.4 Arche scalar 4139 samples, 4138 hits, 8 pauses: 0 ms / 0 rad PASS");
    }
}
