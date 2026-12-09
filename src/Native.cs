using System;
using System.Runtime.InteropServices;

namespace UsageWidget
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        public const int WM_NCLBUTTONDOWN = 0x00A1;
        public const int HTCAPTION = 2;
        public const int WM_DPICHANGED = 0x02E0;
        public const int WS_EX_TOOLWINDOW = 0x00000080;

        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string className, string windowName);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int index, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong32(IntPtr hWnd, int index, int value);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;

        public static void SendToBottom(IntPtr hWnd) =>
            SetWindowPos(hWnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);

        /// <summary>
        /// Owning the widget by the desktop (Progman) keeps it visible on "Show desktop" (Win+D),
        /// the way desktop gadgets behave. Zero restores a normal unowned window.
        /// </summary>
        public static void SetOwner(IntPtr hWnd, IntPtr owner)
        {
            const int GWLP_HWNDPARENT = -8;
            if (IntPtr.Size == 8) SetWindowLongPtr64(hWnd, GWLP_HWNDPARENT, owner);
            else SetWindowLong32(hWnd, GWLP_HWNDPARENT, owner.ToInt32());
        }

        public static int DpiFor(IntPtr hWnd)
        {
            try
            {
                int dpi = (int)GetDpiForWindow(hWnd);
                return dpi > 0 ? dpi : 96;
            }
            catch (EntryPointNotFoundException) { return 96; }
        }

        /// <summary>Windows 11 rounded corners with a matching 1px border. False on Windows 10.</summary>
        public static bool TryRoundCorners(IntPtr hWnd, int borderColorRef)
        {
            try
            {
                int round = 2; // DWMWCP_ROUND
                if (DwmSetWindowAttribute(hWnd, 33, ref round, sizeof(int)) != 0) return false;
                DwmSetWindowAttribute(hWnd, 34, ref borderColorRef, sizeof(int)); // DWMWA_BORDER_COLOR
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        /// <summary>
        /// Hands idle pages back to Windows after each poll. The widget sleeps for most of its life,
        /// so this keeps its resident memory near the minimum.
        /// </summary>
        public static void TrimMemory()
        {
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch { /* cosmetic only */ }
        }
    }
}
