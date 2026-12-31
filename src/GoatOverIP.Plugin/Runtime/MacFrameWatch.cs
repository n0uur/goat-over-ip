using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // On macOS one native timer runs every frame of the game, and sometimes it gets cancelled without a successor: the game stands
    // still until its window loses or gains the focus, because Unity makes a new timer then. This has Unity make one right away,
    // before the main thread goes to sleep. A second thread does it later should that ever fail.
    internal static class MacFrameWatch
    {
        private const double StuckAfter = 2.0, AskAgain = 5.0;
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string System_ = "/usr/lib/libSystem.B.dylib";
        private const ulong BeforeWaiting = 1UL << 5;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ObserverCallback(IntPtr observer, ulong activity, IntPtr info);
        // Native code holds on to it.
        private static readonly ObserverCallback OnBeforeWaiting = BeforeSleep;
        private static IntPtr _observer, _isValid, _timerField;
        // For tests: leaves the work to the second thread.
        internal static bool OnlyThread;

        private static FileLogger _log;
        private static IntPtr _player, _renew, _perform;
        private static long _lastFrame;
        private static volatile bool _running, _asked;

        // For tests: also reports what the timer looks like. Reads it from another thread, which is only safe while the game stands still.
        internal static bool Diagnose;

        private static double SinceLastFrame => (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastFrame)) / (double)Stopwatch.Frequency;

        // On the main thread.
        public static void Start(FileLogger log)
        {
            if (Application.platform != RuntimePlatform.OSXPlayer || _running) return;
            _log = log;
            try
            {
                _player = Send(Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication")), sel_registerName("delegate"));
                _renew = sel_registerName("UpdateTimer");
                _perform = sel_registerName("performSelectorOnMainThread:withObject:waitUntilDone:");
                if (_player == IntPtr.Zero || class_getInstanceMethod(object_getClass(_player), _renew) == IntPtr.Zero)
                {
                    log.Warn("[FRAMES] This version of the game has no frame timer to look after.");
                    return;
                }
                _isValid = sel_registerName("isValid");
                IntPtr field = class_getInstanceVariable(object_getClass(_player), "m_UpdateTimer");
                if (field != IntPtr.Zero)
                {
                    _timerField = IntPtr.Add(_player, (int)ivar_getOffset(field));
                    // The loop compares this name by address, so it has to be the system's own.
                    IntPtr commonModes = Marshal.ReadIntPtr(dlsym(new IntPtr(-2), "kCFRunLoopCommonModes"));
                    _observer = CFRunLoopObserverCreate(IntPtr.Zero, BeforeWaiting, true, new IntPtr(int.MaxValue), OnBeforeWaiting, IntPtr.Zero);
                    CFRunLoopAddObserver(CFRunLoopGetMain(), _observer, commonModes);
                }
            }
            catch (Exception e)
            {
                log.Warn($"[FRAMES] Cannot look after the frame timer: {e.Message}");
                return;
            }
            _running = true;
            new Thread(Watch) { IsBackground = true, Name = "GoatOverIP frame watch" }.Start();
        }

        public static void Stop()
        {
            _running = false;
            if (_observer != IntPtr.Zero) CFRunLoopObserverInvalidate(_observer);
            _observer = IntPtr.Zero;
        }

        // On the main thread, whenever it has nothing left to do and is about to wait for the next event or timer.
        private static void BeforeSleep(IntPtr observer, ulong activity, IntPtr info)
        {
            try
            {
                if (!_running || OnlyThread) return;
                IntPtr timer = Timer();
                // None at all is Unity's own decision, for example while it is paused or still starting.
                if (timer == IntPtr.Zero || SendBool(timer, _isValid)) return;
                Send(_player, _renew);
                _log.Info("[FRAMES] The frame timer was cancelled, made a new one.");
            }
            catch (Exception e)
            {
                // Must not reach the native caller.
                _running = false;
                _log.Warn($"[FRAMES] Stopped looking after the frame timer: {e.Message}");
            }
        }

        // On the main thread, every frame.
        public static void Frame()
        {
            if (_asked)
            {
                _asked = false;
                _log.Info($"[FRAMES] The game runs again after standing still for {SinceLastFrame:F1} s.");
            }
            Interlocked.Exchange(ref _lastFrame, Stopwatch.GetTimestamp());
        }

        private static void Watch()
        {
            double next = StuckAfter;
            while (_running)
            {
                Thread.Sleep(250);
                // Still starting.
                if (Interlocked.Read(ref _lastFrame) == 0) continue;
                double still = SinceLastFrame;
                if (still < StuckAfter) next = StuckAfter;
                if (still < next || !_running) continue;
                next = still + AskAgain;
                try
                {
                    if (Diagnose) _log.Info($"[FRAMES] {Describe()}");
                    _asked = true;
                    // A game that is only busy, for example loading, gets to this afterwards; a fresh timer does no harm then.
                    SendPerform(_player, _perform, _renew, IntPtr.Zero, false);
                    _log.Info($"[FRAMES] No frame for {still:F1} s, asked for a new timer.");
                }
                catch (Exception e)
                {
                    _log.Warn($"[FRAMES] Could not ask for a new timer: {e.Message}");
                    return;
                }
            }
        }

        private static IntPtr Timer() => _timerField == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(_timerField);

        // For tests.
        internal static void BreakTimer() => Send(Timer(), sel_registerName("invalidate"));

        private static string Describe()
        {
            IntPtr timer = Timer();
            if (timer == IntPtr.Zero) return "There is no timer.";
            bool valid = SendBool(timer, _isValid);
            double due = valid ? SendDouble(Send(timer, sel_registerName("fireDate")), sel_registerName("timeIntervalSinceNow")) : 0.0;
            return $"Timer valid={valid} due in {due:F3} s, every {SendDouble(timer, sel_registerName("timeInterval")):F4} s.";
        }

        [DllImport(System_)] private static extern IntPtr dlsym(IntPtr library, [MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetMain();
        [DllImport(CoreFoundation)] private static extern void CFRunLoopAddObserver(IntPtr loop, IntPtr observer, IntPtr mode);
        [DllImport(CoreFoundation)] private static extern void CFRunLoopObserverInvalidate(IntPtr observer);
        [DllImport(CoreFoundation)]
        private static extern IntPtr CFRunLoopObserverCreate(IntPtr allocator, ulong activities, [MarshalAs(UnmanagedType.I1)] bool repeats,
            IntPtr order, ObserverCallback callback, IntPtr context);
        [DllImport(ObjC)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport(ObjC)] private static extern IntPtr object_getClass(IntPtr instance);
        [DllImport(ObjC)] private static extern IntPtr class_getInstanceMethod(IntPtr type, IntPtr selector);
        [DllImport(ObjC)] private static extern IntPtr class_getInstanceVariable(IntPtr type, [MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport(ObjC)] private static extern IntPtr ivar_getOffset(IntPtr variable);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr self, IntPtr selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern double SendDouble(IntPtr self, IntPtr selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool SendBool(IntPtr self, IntPtr selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern void SendPerform(IntPtr self, IntPtr selector, IntPtr action, IntPtr argument, [MarshalAs(UnmanagedType.I1)] bool wait);
    }
}
