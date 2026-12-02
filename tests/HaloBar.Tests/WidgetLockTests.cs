using System.Runtime.InteropServices;
using HaloBar.Platform;

namespace HaloBar.Tests;

/// <summary>A locked desktop widget can't be dragged (it says so instead); an unlocked one moves.</summary>
public class WidgetLockTests
{
    private const uint WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_MOUSEMOVE = 0x200;

    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static IntPtr At(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));

    /// <summary>Presses at (10,10), drags to (10+dx, 10+dy) in a few steps, releases.</summary>
    private static (int Left, int Top, bool Blocked, bool Moved, bool Clicked) Drag(bool locked, int dx, int dy)
    {
        using var window = new WidgetWindow();
        window.Place(200, 200, 160, 90);
        window.IsLocked = () => locked;
        bool blocked = false, moved = false, clicked = false;
        window.DragBlocked += () => blocked = true;
        window.Moved += (_, _) => moved = true;
        window.Clicked += (_, _) => clicked = true;
        var start = window.Rect;
        SendMessageW(window.Handle, WM_LBUTTONDOWN, 1, At(10, 10));
        for (var i = 1; i <= 4; i++)
        {
            // Positions are relative to the window as it is now (it may already have moved).
            var r = window.Rect;
            var sx = start.Left + 10 + dx * i / 4;
            var sy = start.Top + 10 + dy * i / 4;
            SendMessageW(window.Handle, WM_MOUSEMOVE, 1, At(sx - r.Left, sy - r.Top));
        }
        var end = window.Rect;
        SendMessageW(window.Handle, WM_LBUTTONUP, 0, At(10 + dx - (end.Left - start.Left), 10 + dy - (end.Top - start.Top)));
        var final = window.Rect;
        return (final.Left - start.Left, final.Top - start.Top, blocked, moved, clicked);
    }

    [Fact]
    public void LockedWidgetStaysPut()
    {
        var r = Drag(locked: true, 80, 40);
        Assert.Equal(0, r.Left);
        Assert.Equal(0, r.Top);
        Assert.True(r.Blocked);
        Assert.False(r.Moved);
        Assert.False(r.Clicked); // a blocked drag isn't a click either
    }

    [Fact]
    public void UnlockedWidgetMoves()
    {
        var r = Drag(locked: false, 80, 40);
        Assert.Equal(80, r.Left);
        Assert.Equal(40, r.Top);
        Assert.False(r.Blocked);
        Assert.True(r.Moved);
    }

    [Fact]
    public void LockedWidgetStillTakesClicks()
    {
        var r = Drag(locked: true, 1, 1);
        Assert.True(r.Clicked);
        Assert.False(r.Blocked);
    }
}
