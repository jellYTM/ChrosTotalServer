using System;
using System.Runtime.InteropServices;

namespace ChrosTouchServer
{
    // Win32 APIの定義クラス
    public static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_TOUCH_INFO {
            public POINTER_INFO pointerInfo;
            public TouchFlags touchFlags;
            public TouchMask touchMask;
            public RECT rcContact;
            public RECT rcContactRaw;
            public uint orientation;
            public uint pressure;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_INFO {
            public PointerInputType pointerType;
            public uint pointerId;
            public uint frameId;
            public PointerFlags pointerFlags;
            public IntPtr sourceDevice;
            public IntPtr hwndTarget;
            public POINT ptPixelLocation;
            public POINT ptHimetricLocation;
            public POINT ptPixelLocationRaw;
            public POINT ptHimetricLocationRaw;
            public uint dwTime;
            public uint historyCount;
            public int InputData;
            public uint dwKeyStates;
            public ulong PerformanceCount;
            public int ButtonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }

        public enum PointerInputType { PT_TOUCH = 2 }

        [Flags]
        public enum PointerFlags : uint {
            InRange = 0x00000002,
            InContact = 0x00000004,
            Down = 0x00010000,
            Update = 0x00020000,
            Up = 0x00040000,
        }

        [Flags] public enum TouchFlags { NONE = 0x00000000 }
        [Flags] public enum TouchMask { NONE = 0x00000000, CONTACTAREA = 0x00000001 }

        [DllImport("user32.dll")]
        public static extern bool InitializeTouchInjection(uint maxCount, uint dwMode);

        [DllImport("user32.dll")]
        public static extern bool InjectTouchInput(uint count, [In] POINTER_TOUCH_INFO[] contacts);
    }

    // 実際にタッチ処理を行うヘルパークラス
    public static class TouchInjector
    {
        public static void Inject(int androidAction, int x, int y)
        {
            NativeMethods.PointerFlags flags = NativeMethods.PointerFlags.InRange | NativeMethods.PointerFlags.InContact;
            
            switch (androidAction)
            {
                case 0: // ACTION_DOWN
                    flags |= NativeMethods.PointerFlags.Down;
                    break;
                case 1: // ACTION_UP
                    flags |= NativeMethods.PointerFlags.Up;
                    flags &= ~NativeMethods.PointerFlags.InContact;
                    break;
                case 2: // ACTION_MOVE
                    flags |= NativeMethods.PointerFlags.Update;
                    break;
                default: return;
            }

            var contact = new NativeMethods.POINTER_TOUCH_INFO();
            contact.pointerInfo.pointerType = NativeMethods.PointerInputType.PT_TOUCH;
            contact.pointerInfo.pointerId = 1; 
            contact.pointerInfo.ptPixelLocation.X = x;
            contact.pointerInfo.ptPixelLocation.Y = y;
            contact.pointerInfo.pointerFlags = flags;
            
            // タッチ範囲（指の太さ）を擬似的に設定
            contact.rcContact.left = x - 5;
            contact.rcContact.top = y - 5;
            contact.rcContact.right = x + 5;
            contact.rcContact.bottom = y + 5;
            contact.touchMask = NativeMethods.TouchMask.CONTACTAREA;

            NativeMethods.InjectTouchInput(1, new[] { contact });
        }
    }
}