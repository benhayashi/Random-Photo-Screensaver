using System;
using System.IO;
using System.Runtime.InteropServices;

namespace RPS.Media
{
    /// <summary>
    /// Native P/Invoke bindings for libmpv-2.dll (64-bit Windows mpv build).
    /// </summary>
    public static class LibMpvInterop
    {
        private const string DllName = "libmpv-2.dll";

        public const int MpvEventNone = 0;
        public const int MpvEventShutdown = 1;
        public const int MpvEventCommandReply = 5;
        public const int MpvEventStartFile = 6;
        public const int MpvEventEndFile = 7;
        public const int MpvEventFileLoaded = 8;
        public const int MpvEventVideoReconfig = 17;
        public const int MpvEventPlaybackRestart = 21;

        public const int MpvFormatNone = 0;
        public const int MpvFormatString = 1;
        public const int MpvFormatInt64 = 4;
        public const int MpvFormatDouble = 5;

        [StructLayout(LayoutKind.Sequential)]
        public struct MpvEvent
        {
            public int event_id;
            public int error;
            public ulong reply_userdata;
            public IntPtr data;
        }

        public const string LibMpvPathEnvVar = "RPS_LIBMPV_PATH";

        static LibMpvInterop()
        {
            NativeLibrary.SetDllImportResolver(typeof(LibMpvInterop).Assembly, (libraryName, assembly, searchPath) =>
            {
                if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
                    return IntPtr.Zero;

                return TryLoadLibMpv(out IntPtr handle) ? handle : IntPtr.Zero;
            });
        }

        private static bool TryLoadLibMpv(out IntPtr handle)
        {
            string envPath = Environment.GetEnvironmentVariable(LibMpvPathEnvVar);
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                string candidate = Directory.Exists(envPath) ? Path.Combine(envPath, DllName) : envPath;
                if (File.Exists(candidate) && NativeLibrary.TryLoad(Path.GetFullPath(candidate), out handle))
                    return true;
            }

            string localPath = Path.Combine(AppContext.BaseDirectory, DllName);
            if (File.Exists(localPath) && NativeLibrary.TryLoad(localPath, out handle))
                return true;

            return NativeLibrary.TryLoad(DllName, typeof(LibMpvInterop).Assembly, null, out handle);
        }

        public static bool IsAvailable()
        {
            if (TryLoadLibMpv(out IntPtr handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
            return false;
        }

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpv_create();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_initialize(IntPtr ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpv_terminate_destroy(IntPtr ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_option(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, ref long data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out double data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_command(IntPtr ctx, IntPtr[] args);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpv_command_async(IntPtr ctx, ulong reply_userdata, IntPtr[] args);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpv_wakeup(IntPtr ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpv_free(IntPtr data);

        public static int Command(IntPtr ctx, params string[] args)
        {
            return DispatchCommand(ctx, async: false, replyUserdata: 0, args);
        }

        public static int CommandAsync(IntPtr ctx, ulong replyUserdata, params string[] args)
        {
            return DispatchCommand(ctx, async: true, replyUserdata, args);
        }

        private static int DispatchCommand(IntPtr ctx, bool async, ulong replyUserdata, string[] args)
        {
            if (ctx == IntPtr.Zero) return -1;
            var ptrs = new IntPtr[args.Length + 1];
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                }
                ptrs[args.Length] = IntPtr.Zero;
                return async
                    ? mpv_command_async(ctx, replyUserdata, ptrs)
                    : mpv_command(ctx, ptrs);
            }
            finally
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (ptrs[i] != IntPtr.Zero)
                        Marshal.FreeCoTaskMem(ptrs[i]);
                }
            }
        }
    }
}
