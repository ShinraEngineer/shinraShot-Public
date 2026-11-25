// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shinra CC

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using ShinraShot.Core.Capture;
using ShinraShot.Core.Imaging;
using ShinraShot.Core.Platform;
using ShinraShot.Core.Platform.Linux;
using SkiaSharp;

namespace ShinraShot.App.Platform.Linux;

/// <summary>
/// Native Wayland screen capture. Wayland does not let a client read the root window the
/// way X11 does, so we ask the desktop's own screenshot tool for a full-desktop PNG and
/// decode it here. Region selection still happens in the existing overlay, which crops the
/// returned frame; no compositor-specific UI is needed.
///
/// Tool preference:
///   KDE Plasma  -> spectacle -b -n -f -o &lt;file&gt;
///   wlroots     -> grim &lt;file&gt;
///   GNOME       -> gnome-screenshot -f &lt;file&gt;
///
/// The X11 backend is kept for display geometry (XWayland always exposes the virtual
/// desktop) and as the fallback when none of the tools are installed.
/// </summary>
internal static class LinuxWaylandCapture
{
    /// <summary>
    /// Called once at startup on Linux, before any capture backend is created. Registers a
    /// native Wayland backend when the session is Wayland and a supported capture tool exists.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static void TryRegister()
    {
        if (LinuxSession.DetectDisplayServer() != LinuxDisplayServer.Wayland)
            return;
        if (!WaylandScreenshotBackend.IsAvailable)
            return;

        PlatformServices.RegisterLinuxWaylandBackend(() => new WaylandScreenshotBackend());
    }
}

/// <summary>Wayland capture through the desktop's native screenshot helper.</summary>
[SupportedOSPlatform("linux")]
internal sealed class WaylandScreenshotBackend : ICaptureBackend
{
    private enum Tool
    {
        Spectacle,
        Grim,
        GnomeScreenshot,
    }

    private readonly LinuxCaptureBackend _geometry = new();
    private readonly Tool _tool;

    public WaylandScreenshotBackend()
    {
        _tool = DetectTool() ?? throw new PlatformNotSupportedException(
            "No Wayland screenshot tool found. Install spectacle (KDE), grim (wlroots), " +
            "or gnome-screenshot (GNOME).");
    }

    public static bool IsAvailable => DetectTool() is not null;

    /// <summary>
    /// XWayland's root geometry. The screenshot itself may be at a higher native resolution;
    /// <see cref="Capture"/> maps the requested rectangle onto the decoded frame.
    /// </summary>
    public ScreenRect VirtualBounds
    {
        get
        {
            try { return _geometry.VirtualBounds; }
            catch { return default; }
        }
    }

    public IReadOnlyList<ScreenInfo> GetScreens()
    {
        try { return _geometry.GetScreens(); }
        catch { return Array.Empty<ScreenInfo>(); }
    }

    public CapturedImage Capture(ScreenRect region)
    {
        var full = CaptureFull();

        // Full-desktop grab (the common path): no crop, keep native resolution.
        var bounds = VirtualBounds;
        if (region.IsEmpty || bounds.IsEmpty)
            return full;

        // The requested rectangle is in XWayland virtual coordinates; the PNG is at the
        // compositor's native pixel size. Map between the two before cropping.
        double sx = full.Width / (double)bounds.Width;
        double sy = full.Height / (double)bounds.Height;
        int x = (int)Math.Round((region.X - bounds.X) * sx);
        int y = (int)Math.Round((region.Y - bounds.Y) * sy);
        int w = (int)Math.Round(region.Width * sx);
        int h = (int)Math.Round(region.Height * sy);
        return full.Crop(x, y, w, h);
    }

    private CapturedImage CaptureFull()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"shinrashot-{Environment.ProcessId}-{Guid.NewGuid():N}.png");

        try
        {
            RunCaptureTool(path);
            return DecodePng(path);
        }
        finally
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    private void RunCaptureTool(string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ToolName(_tool),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        switch (_tool)
        {
            case Tool.Spectacle:
                psi.ArgumentList.Add("-b");   // background: capture and exit
                psi.ArgumentList.Add("-n");   // no notification
                psi.ArgumentList.Add("-f");   // full desktop
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(path);
                break;
            case Tool.Grim:
                psi.ArgumentList.Add(path);
                break;
            case Tool.GnomeScreenshot:
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(path);
                break;
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");

        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) stderr.AppendLine(e.Data);
        };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        if (!process.WaitForExit(20_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException($"{psi.FileName} did not finish within 20 seconds.");
        }

        if (process.ExitCode != 0)
        {
            string detail = stderr.ToString().Trim();
            throw new InvalidOperationException(
                $"{psi.FileName} exited with code {process.ExitCode}" +
                (detail.Length > 0 ? $": {detail}" : "."));
        }

        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new InvalidOperationException($"{psi.FileName} did not produce a screenshot.");
    }

    private static CapturedImage DecodePng(string path)
    {
        using var decoded = SKBitmap.Decode(path)
            ?? throw new InvalidOperationException("The screenshot could not be decoded as a PNG.");

        // Normalise to tightly packed, top-down BGRA8888 — the currency used by the app.
        var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var converted = new SKBitmap(info);
        using (var canvas = new SKCanvas(converted))
            canvas.DrawBitmap(decoded, 0, 0);

        int rowBytes = converted.RowBytes;
        int packedRowBytes = converted.Width * 4;
        var raw = new byte[rowBytes * converted.Height];
        Marshal.Copy(converted.GetPixels(), raw, 0, raw.Length);

        var pixels = new byte[packedRowBytes * converted.Height];
        if (rowBytes == packedRowBytes)
        {
            Buffer.BlockCopy(raw, 0, pixels, 0, pixels.Length);
        }
        else
        {
            for (int y = 0; y < converted.Height; y++)
                Buffer.BlockCopy(raw, y * rowBytes, pixels, y * packedRowBytes, packedRowBytes);
        }

        var image = new CapturedImage(converted.Width, converted.Height, pixels);
        image.ForceOpaque();   // screenshots have no meaningful alpha
        return image;
    }

    private static Tool? DetectTool()
    {
        string desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty;
        bool kde = desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase);
        bool gnome = desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase)
                     || desktop.Contains("Unity", StringComparison.OrdinalIgnoreCase);
        bool wlroots = new[] { "sway", "hyprland", "river", "wayfire", "labwc", "niri" }
            .Any(name => desktop.Contains(name, StringComparison.OrdinalIgnoreCase));

        // Prefer the tool that belongs to the running desktop; a mismatched tool fails
        // (grim needs wlr-screencopy, spectacle needs KWin) and would hide the X11 fallback.
        if (kde) return OnPath("spectacle") ? Tool.Spectacle : null;
        if (gnome) return OnPath("gnome-screenshot") ? Tool.GnomeScreenshot : null;
        if (wlroots) return OnPath("grim") ? Tool.Grim : null;

        // Unknown/other Wayland compositor: take the first helper that exists.
        if (OnPath("spectacle")) return Tool.Spectacle;
        if (OnPath("grim")) return Tool.Grim;
        if (OnPath("gnome-screenshot")) return Tool.GnomeScreenshot;
        return null;
    }

    private static string ToolName(Tool tool) => tool switch
    {
        Tool.Spectacle => "spectacle",
        Tool.Grim => "grim",
        Tool.GnomeScreenshot => "gnome-screenshot",
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    private static bool OnPath(string name)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
            return false;

        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, name)))
                    return true;
            }
            catch { /* malformed PATH entry */ }
        }
        return false;
    }
}
