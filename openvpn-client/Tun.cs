using System;
using System.IO;
using System.Runtime.InteropServices;

namespace VetroOvpn
{
    /// <summary>A tun interface through /dev/net/tun. The C library is the only native code used, and it is the TV's own.</summary>
    class Tun : IDisposable
    {
        const string LibC = "libc.so.6";
        [DllImport(LibC, SetLastError = true)] static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
        [DllImport(LibC, SetLastError = true)] static extern int close(int fd);
        [DllImport(LibC, SetLastError = true)] static extern int ioctl(int fd, UIntPtr request, byte[] arg);
        [DllImport(LibC, SetLastError = true)] static extern IntPtr read(int fd, ref byte buf, UIntPtr n);
        [DllImport(LibC, SetLastError = true)] static extern IntPtr write(int fd, ref byte buf, UIntPtr n);
        [StructLayout(LayoutKind.Sequential)] struct PollFd { public int fd; public short events, revents; }
        [DllImport(LibC, SetLastError = true)] static extern int poll(ref PollFd p, UIntPtr n, int timeout);

        const int O_RDWR = 2, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;
        const uint TUNSETIFF = 0x400454ca;
        int fd = -1;

        public static string Check()
        {
            int f = open("/dev/net/tun", O_RDWR | O_CLOEXEC);
            if (f < 0) return "/dev/net/tun cannot be opened (error " + Marshal.GetLastWin32Error() + ")";
            close(f);
            return null;
        }

        public Tun(string name)
        {
            fd = open("/dev/net/tun", O_RDWR | O_NONBLOCK | O_CLOEXEC);
            if (fd < 0) throw new IOException("/dev/net/tun cannot be opened (error " + Marshal.GetLastWin32Error() + ")");
            var ifr = new byte[64];                                   // struct ifreq: 32 bytes on 32-bit systems, 40 on 64-bit ones
            for (int i = 0; i < name.Length && i < 15; i++) ifr[i] = (byte)name[i];
            BitConverter.GetBytes((short)(0x0001 | 0x1000)).CopyTo(ifr, 16);   // IFF_TUN | IFF_NO_PI
            if (ioctl(fd, (UIntPtr)TUNSETIFF, ifr) < 0)
            {
                int e = Marshal.GetLastWin32Error();
                close(fd); fd = -1;
                throw new IOException("The tunnel interface could not be made (error " + e + ")");
            }
        }

        /// <summary>One packet, 0 when none came within the timeout, -1 when the interface is gone.</summary>
        public int Read(byte[] buf, int at, int max, int timeoutMs)
        {
            int n = (int)read(fd, ref buf[at], (UIntPtr)(uint)max);
            if (n > 0) return n;
            int e = Marshal.GetLastWin32Error();
            if (n < 0 && e != 11 && e != 4 && e != 5) return -1;       // EAGAIN, EINTR; EIO: the interface is down for now
            var p = new PollFd { fd = fd, events = 1 };
            poll(ref p, (UIntPtr)1, e == 5 ? 0 : timeoutMs);
            if (e == 5) System.Threading.Thread.Sleep(timeoutMs);
            return 0;
        }

        public void Write(byte[] buf, int at, int n) { write(fd, ref buf[at], (UIntPtr)(uint)n); }   // a full queue drops the packet, as a network does

        public void Dispose() { int f = fd; fd = -1; if (f >= 0) close(f); }
    }
}
