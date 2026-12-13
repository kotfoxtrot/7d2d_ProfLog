using System;
using System.IO;
using System.Runtime.InteropServices;

namespace ProfLog
{
    public static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec
        {
            public long Sec;
            public long Nsec;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Mallinfo2
        {
            public UIntPtr Arena;
            public UIntPtr Ordblks;
            public UIntPtr Smblks;
            public UIntPtr Hblks;
            public UIntPtr Hblkhd;
            public UIntPtr Usmblks;
            public UIntPtr Fsmblks;
            public UIntPtr Uordblks;
            public UIntPtr Fordblks;
            public UIntPtr Keepcost;
        }

        private const int ClockThreadCpu = 3;
        private const int RtldNow = 2;
        private const int RtldNoload = 4;

        [DllImport("libc.so.6", EntryPoint = "clock_gettime")]
        private static extern int clock_gettime(int clk, out Timespec ts);

        [DllImport("libc.so.6", EntryPoint = "dlsym")]
        private static extern IntPtr dlsym_c(IntPtr handle, string name);

        [DllImport("libc.so.6", EntryPoint = "dlopen")]
        private static extern IntPtr dlopen_c(string file, int flags);

        [DllImport("libdl.so.2", EntryPoint = "dlsym")]
        private static extern IntPtr dlsym_dl(IntPtr handle, string name);

        [DllImport("libdl.so.2", EntryPoint = "dlopen")]
        private static extern IntPtr dlopen_dl(string file, int flags);

        [DllImport("libc.so.6", EntryPoint = "mallinfo2")]
        private static extern Mallinfo2 mallinfo2();

        public static volatile bool CpuOk = true;
        public static volatile bool MallinfoOk = true;
        private static int dlMode;

        public static long ThreadCpuNs()
        {
            if (!CpuOk)
            {
                return -1L;
            }
            try
            {
                Timespec ts;
                if (clock_gettime(ClockThreadCpu, out ts) != 0)
                {
                    return -1L;
                }
                return ts.Sec * 1000000000L + ts.Nsec;
            }
            catch
            {
                CpuOk = false;
                return -1L;
            }
        }

        public static bool ReadMallinfo(out Mallinfo2 mi)
        {
            mi = default(Mallinfo2);
            if (!MallinfoOk)
            {
                return false;
            }
            try
            {
                mi = mallinfo2();
                return true;
            }
            catch
            {
                MallinfoOk = false;
                return false;
            }
        }

        private static IntPtr DlSym(IntPtr handle, string name)
        {
            if (dlMode == 0)
            {
                try
                {
                    IntPtr r = dlsym_c(handle, name);
                    dlMode = 1;
                    return r;
                }
                catch
                {
                    dlMode = 2;
                }
            }
            try
            {
                return (dlMode == 1) ? dlsym_c(handle, name) : dlsym_dl(handle, name);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private static IntPtr DlOpenLoaded(string file)
        {
            try
            {
                return (dlMode == 2) ? dlopen_dl(file, RtldNow | RtldNoload) : dlopen_c(file, RtldNow | RtldNoload);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public static IntPtr Open(string file)
        {
            if (dlMode == 0)
            {
                try
                {
                    IntPtr r = dlopen_c(file, RtldNow);
                    dlMode = 1;
                    return r;
                }
                catch
                {
                    dlMode = 2;
                }
            }
            try
            {
                return (dlMode == 1) ? dlopen_c(file, RtldNow) : dlopen_dl(file, RtldNow);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public static IntPtr SymOf(IntPtr handle, string name)
        {
            if (handle == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            return DlSym(handle, name);
        }

        private static IntPtr[] handles;

        public static string HandleSource = "none";

        public static IntPtr Sym(string name)
        {
            IntPtr p = DlSym(IntPtr.Zero, name);
            if (p != IntPtr.Zero)
            {
                HandleSource = "global";
                return p;
            }
            if (handles == null)
            {
                handles = OpenGcLibrary();
            }
            for (int i = 0; i < handles.Length; i++)
            {
                if (handles[i] == IntPtr.Zero)
                {
                    continue;
                }
                p = DlSym(handles[i], name);
                if (p != IntPtr.Zero)
                {
                    return p;
                }
            }
            return IntPtr.Zero;
        }

        private static IntPtr[] OpenGcLibrary()
        {
            string[] names = new string[3];
            names[0] = "libmonoboehm-2.0.so.1";
            names[1] = "libmonobdwgc-2.0.so";
            try
            {
                names[2] = Path.Combine(Path.Combine(Path.Combine(UnityEngine.Application.dataPath, "MonoBleedingEdge"), "x86_64"), "libmonobdwgc-2.0.so");
            }
            catch
            {
                names[2] = null;
            }
            IntPtr[] r = new IntPtr[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i] == null)
                {
                    continue;
                }
                r[i] = DlOpenLoaded(names[i]);
                if (r[i] != IntPtr.Zero && HandleSource == "none")
                {
                    HandleSource = names[i];
                }
            }
            return r;
        }
    }
}
