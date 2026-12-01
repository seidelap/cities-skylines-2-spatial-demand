using System;
using System.Collections.Generic;
using SpatialDemand.Core;

// The switching rule every capability must follow: Off means vanilla, Observe changes
// nothing, leaving Apply always releases, maintenance always runs, faults stay local.
internal static class CapabilityTests
{
    private sealed class Recorder : ICapabilityHooks
    {
        public readonly List<string> Calls = new List<string>();
        public string? ThrowOn;
        public void Release() { Calls.Add("release"); if (ThrowOn == "release") throw new InvalidOperationException("release failed"); }
        public void Maintain() { Calls.Add("maintain"); if (ThrowOn == "maintain") throw new InvalidOperationException("maintain failed"); }
        public void Run(bool apply) { Calls.Add(apply ? "apply" : "observe"); if (ThrowOn == "run") throw new InvalidOperationException("run failed"); }
        public int Count(string call) => Calls.FindAll(c => c == call).Count;
    }

    public static void Run(Action<string, Action> test)
    {
        test("off maintains but does no work", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Off, hooks);
            Assert.Equal("maintain", string.Join(",", hooks.Calls));
            Assert.Equal(CapabilityMode.Off, sw.Current);
        });

        test("observe runs without applying", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Observe, hooks);
            Assert.Equal("maintain,observe", string.Join(",", hooks.Calls));
        });

        test("apply runs and applies", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Apply, hooks);
            Assert.Equal("maintain,apply", string.Join(",", hooks.Calls));
            Assert.Equal(CapabilityMode.Apply, sw.Current);
        });

        test("leaving apply for observe or off releases exactly once", () =>
        {
            foreach (var next in new[] { CapabilityMode.Observe, CapabilityMode.Off })
            {
                var hooks = new Recorder(); var sw = new CapabilitySwitch();
                sw.Step(CapabilityMode.Apply, hooks);
                sw.Step(next, hooks);
                sw.Step(next, hooks);
                Assert.Equal(1, hooks.Count("release"));
                Assert.Equal(next, sw.Current);
            }
        });

        test("release happens before the next mode's work", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Apply, hooks);
            hooks.Calls.Clear();
            sw.Step(CapabilityMode.Observe, hooks);
            Assert.Equal("release,maintain,observe", string.Join(",", hooks.Calls));
        });

        test("modes that never applied never release", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            foreach (var mode in new[] { CapabilityMode.Off, CapabilityMode.Observe, CapabilityMode.Off, CapabilityMode.Observe })
                sw.Step(mode, hooks);
            sw.Shutdown(hooks);
            Assert.Equal(0, hooks.Count("release"));
        });

        test("step reports the previous mode", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            Assert.Equal(CapabilityMode.Off, sw.Step(CapabilityMode.Observe, hooks));
            Assert.Equal(CapabilityMode.Observe, sw.Step(CapabilityMode.Apply, hooks));
            Assert.Equal(CapabilityMode.Apply, sw.Step(CapabilityMode.Apply, hooks));
        });

        test("a fault while applying releases and stays off", () =>
        {
            var hooks = new Recorder { ThrowOn = "run" }; var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Apply, hooks);
            Assert.True(sw.Faulted);
            Assert.Equal(CapabilityMode.Off, sw.Current);
            Assert.Equal(1, hooks.Count("release"));
            hooks.ThrowOn = null; hooks.Calls.Clear();
            sw.Step(CapabilityMode.Apply, hooks);
            Assert.Equal("maintain", string.Join(",", hooks.Calls));
            Assert.Equal(CapabilityMode.Off, sw.Current);
        });

        test("a fault while observing does not release", () =>
        {
            var hooks = new Recorder { ThrowOn = "run" }; var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Observe, hooks);
            Assert.True(sw.Faulted);
            Assert.Equal(0, hooks.Count("release"));
        });

        test("a failing release is not retried and faults the capability", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Apply, hooks);
            hooks.ThrowOn = "release";
            sw.Step(CapabilityMode.Off, hooks);
            sw.Step(CapabilityMode.Apply, hooks);
            sw.Shutdown(hooks);
            Assert.Equal(1, hooks.Count("release"));
            Assert.True(sw.Faulted);
            Assert.Equal(CapabilityMode.Off, sw.Current);
        });

        test("a failing maintenance faults without throwing", () =>
        {
            var hooks = new Recorder { ThrowOn = "maintain" }; var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Observe, hooks);
            Assert.True(sw.Faulted);
            Assert.Equal("maintain", string.Join(",", hooks.Calls));
            Assert.Equal("maintain failed", sw.Fault!.Message);
        });

        test("the first fault is the one recorded", () =>
        {
            var hooks = new Recorder { ThrowOn = "maintain" }; var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Observe, hooks);
            hooks.ThrowOn = "release";
            sw.Step(CapabilityMode.Observe, hooks);
            Assert.Equal("maintain failed", sw.Fault!.Message);
        });

        test("shutdown releases only an applying capability, once", () =>
        {
            var hooks = new Recorder(); var sw = new CapabilitySwitch();
            sw.Step(CapabilityMode.Apply, hooks);
            sw.Shutdown(hooks);
            sw.Shutdown(hooks);
            Assert.Equal(1, hooks.Count("release"));
            Assert.Equal(CapabilityMode.Off, sw.Current);
        });

        test("two capabilities fault independently", () =>
        {
            var broken = new Recorder { ThrowOn = "run" }; var healthy = new Recorder();
            var a = new CapabilitySwitch(); var b = new CapabilitySwitch();
            a.Step(CapabilityMode.Apply, broken);
            b.Step(CapabilityMode.Apply, healthy);
            Assert.True(a.Faulted);
            Assert.True(!b.Faulted, "healthy capability was faulted");
            Assert.Equal(CapabilityMode.Apply, b.Current);
        });
    }
}
