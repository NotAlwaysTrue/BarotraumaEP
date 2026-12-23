#if CLIENT
using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EPProbe;

/// <summary>
/// Saves what the game window shows as a PNG, so an agent can look at the screen without screen automation.
/// The capture happens in a postfix on GameMain.Draw, i.e. after the whole frame is drawn and before it is presented.
/// </summary>
internal static class Screenshot
{
    private sealed class Pending
    {
        public string Path;
        public float Scale;
        public readonly TaskCompletionSource<JsonObject> Done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly object Gate = new object();
    private static Pending pending;

    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(GameMain), "Draw"),
            postfix: new HarmonyMethod(typeof(Screenshot), nameof(DrawPostfix)));
    }

    /// <summary>Called from the HTTP thread; blocks until the next frame has been drawn and saved.</summary>
    public static JsonObject Take(string path, float scale, int timeoutMs)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            path = System.IO.Path.Combine(ProbeIdentity.DataDir, "shots", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
        }
        var request = new Pending { Path = System.IO.Path.GetFullPath(path), Scale = Math.Clamp(scale, 0.1f, 1f) };
        lock (Gate)
        {
            if (pending != null) { throw new InvalidOperationException("another screenshot is in progress"); }
            pending = request;
        }
        try
        {
            if (!request.Done.Task.Wait(timeoutMs)) { throw new TimeoutException("no frame was drawn in time (minimized window?)"); }
            return request.Done.Task.Result;
        }
        finally
        {
            lock (Gate) { if (pending == request) { pending = null; } }
        }
    }

    public static void Cancel()
    {
        lock (Gate)
        {
            pending?.Done.TrySetException(new OperationCanceledException(ProbeIdentity.Name + " unloaded"));
            pending = null;
        }
    }

    private static Color[] Downscale(Color[] src, int w, int h, int outW, int outH)
    {
        var dst = new Color[outW * outH];
        for (int y = 0; y < outH; y++)
        {
            int y0 = y * h / outH, y1 = Math.Max(y0 + 1, (y + 1) * h / outH);
            for (int x = 0; x < outW; x++)
            {
                int x0 = x * w / outW, x1 = Math.Max(x0 + 1, (x + 1) * w / outW);
                int r = 0, g = 0, b = 0, n = 0;
                for (int sy = y0; sy < y1; sy++)
                {
                    int row = sy * w;
                    for (int sx = x0; sx < x1; sx++) { Color c = src[row + sx]; r += c.R; g += c.G; b += c.B; n++; }
                }
                dst[y * outW + x] = new Color(r / n, g / n, b / n, 255);
            }
        }
        return dst;
    }

    private static void DrawPostfix()
    {
        Pending request;
        lock (Gate)
        {
            request = pending;
            pending = null;
        }
        if (request == null) { return; }
        try
        {
            GraphicsDevice gd = GameMain.Instance.GraphicsDevice;
            int w = gd.PresentationParameters.BackBufferWidth, h = gd.PresentationParameters.BackBufferHeight;
            var data = new Color[w * h];
            gd.GetBackBufferData(data);
            for (int i = 0; i < data.Length; i++) { data[i].A = 255; }
            int outW = Math.Max(1, (int)(w * request.Scale)), outH = Math.Max(1, (int)(h * request.Scale));
            // SaveAsPng ignores its width/height arguments on this platform, so shrink on the CPU (box filter).
            if (outW != w || outH != h) { data = Downscale(data, w, h, outW, outH); }
            using var texture = new Texture2D(gd, outW, outH);
            texture.SetData(data);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(request.Path));
            using (FileStream stream = File.Create(request.Path)) { texture.SaveAsPng(stream, outW, outH); }
            request.Done.TrySetResult(new JsonObject
            {
                ["ok"] = true,
                ["path"] = request.Path,
                ["width"] = outW,
                ["height"] = outH,
                ["screen"] = Screen.Selected?.GetType().Name,
            });
        }
        catch (Exception e)
        {
            request.Done.TrySetException(e);
        }
    }
}
#endif
