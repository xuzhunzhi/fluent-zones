using System.Threading;

namespace FluentZones.Core;

/// <summary>
/// 单实例保护：命名互斥体保证同一会话只运行一个 FluentZones。
/// 第二个实例会尝试把已有主窗口唤到前台，然后退出。
/// </summary>
public static class SingleInstance
{
    private static Mutex? _mutex;

    /// <summary>
    /// 获取单实例锁。返回 false 表示已经有实例在运行（<paramref name="alreadyRunning"/> 为 true）。
    /// 互斥体创建失败时不阻止启动，避免因为权限/环境问题完全打不开。
    /// </summary>
    public static bool Acquire(string name, out bool alreadyRunning)
    {
        alreadyRunning = false;

        try
        {
            _mutex = new Mutex(true, @"Local\" + name, out var createdNew);
            if (!createdNew)
            {
                _mutex.Dispose();
                _mutex = null;
                alreadyRunning = true;
                return false;
            }

            return true;
        }
        catch
        {
            _mutex = null;
            return true;
        }
    }

    /// <summary>
    /// 释放单实例锁。重启自己之前调用，否则新进程会认为已有实例在运行而直接退出。
    /// </summary>
    public static void Release()
    {
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch
        {
            // 没有持有锁（或已经释放）时忽略
        }

        _mutex?.Dispose();
        _mutex = null;
    }

    /// <summary>判断命名实例是否已经在运行（不持有锁）。</summary>
    public static bool IsRunning(string name)
    {
        try
        {
            using var existing = Mutex.OpenExisting(@"Local\" + name);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把已有实例的主窗口唤到前台（最小化/托盘隐藏时尽量恢复）。返回是否找到窗口。</summary>
    public static bool ActivateExisting(string windowTitle)
    {
        var hwnd = NativeMethods.FindWindow(null, windowTitle);
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetForegroundWindow(hwnd);
        return true;
    }
}
