using System;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma;

/// <summary>Binds an offscreen target and restores the previous render targets, viewport, and scissor rectangle on disposal.</summary>
/// <remarks>Create and dispose the scope on the main thread. End any active SpriteBatch before changing targets.</remarks>
public sealed class RenderTargetScope : IDisposable
{
    private readonly GraphicsDevice graphics;
    private readonly Thread owner;
    private readonly RenderTargetBinding[] previousTargets;
    private readonly Viewport previousViewport;
    private readonly Rectangle previousScissor;
    private bool disposed;

    public RenderTargetScope(GraphicsDevice graphics, RenderTarget2D target)
    {
        ArgumentNullException.ThrowIfNull(graphics);
        owner = ThreadManager.Current?.MainThread ?? GameMain.MainThread;
        VerifyThread();

        this.graphics = graphics;
        previousTargets = graphics.GetRenderTargets();
        previousViewport = graphics.Viewport;
        previousScissor = graphics.ScissorRectangle;
        try
        {
            graphics.SetRenderTarget(target);
        }
        catch
        {
            Restore();
            throw;
        }
    }

    public void Dispose()
    {
        VerifyThread();
        if (disposed) { return; }
        Restore();
        disposed = true;
    }

    private void VerifyThread()
    {
        if (Thread.CurrentThread != owner)
        {
            throw new InvalidOperationException("Render targets must be changed on the main thread.");
        }
    }

    private void Restore()
    {
        graphics.SetRenderTargets(previousTargets);
        graphics.Viewport = previousViewport;
        graphics.ScissorRectangle = previousScissor;
    }
}
