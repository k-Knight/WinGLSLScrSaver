namespace WinGLSLScrSaver;

using System.Runtime.InteropServices;
using D3D = Vortice.Direct3D11;
using Vortice.Mathematics;
using Vortice.D3DCompiler;
using Vortice.DXGI;

// Partial of CanvasBlit: the present-lane machinery (present_lanes=2).
// EVERY lane window gets its OWN D3D11 device - a real per-window present
// lane. (The previous design shared one second device across all non-owner
// windows: presents serialize on one device at DWM composition granularity,
// so with several monitors their fps diverged under load.) Content crosses
// devices via keyed-mutex shared textures: per-slice mode gives every
// window its OWN shared slice texture (device1 copies the freshly rendered
// slice into it, LaneCopy; the lane device blits it, LaneDraw) - one mutex
// per window, no cross-window contention. Legacy mode shares ONE canvas
// texture + mutex. The mutex only covers the short copy/blit - Present
// runs outside it, in parallel across devices.

internal partial class CanvasBlit
{
    // ---- Present lanes (present_lanes=2) ----------------------------------

    // Per-window lane: device + context + the opened shared canvas + this
    // window's blit pipeline. All members are used only by this window's
    // present thread; the keyed mutex arbitrates GPU access to the shared
    // texture across devices.
    internal sealed class LaneContext
    {
        internal D3D.ID3D11Device Device;
        internal D3D.ID3D11DeviceContext Context;
        internal KeyedMutexRaw Mutex;        // this device's side of the shared-texture mutex
        internal D3D.ID3D11ShaderResourceView Srv;
        internal D3D.ID3D11VertexShader Vs;
        internal D3D.ID3D11PixelShader Ps;
        internal D3D.ID3D11InputLayout Layout;
        internal D3D.ID3D11Buffer Ib;
        internal D3D.ID3D11SamplerState SamplerLinear;
        internal D3D.ID3D11SamplerState SamplerPoint;

        internal void Dispose()
        {
            try { SamplerLinear?.Dispose(); } catch { }
            try { SamplerPoint?.Dispose(); } catch { }
            try { Ib?.Dispose(); } catch { }
            try { Layout?.Dispose(); } catch { }
            try { Ps?.Dispose(); } catch { }
            try { Vs?.Dispose(); } catch { }
            try { Srv?.Dispose(); } catch { }
            try { Mutex?.Dispose(); } catch { }
            try { Context?.Dispose(); } catch { }
            try { Device?.Dispose(); } catch { }
            Mutex = null;
            Context = null;
            Device = null;
        }
    }

    // Device1 side: the shared canvas texture (created once, same
    // dimensions/format as the Pie canvas so CopyResource is valid) and the
    // owner's mutex handle. Live for the whole process.
    private static D3D.ID3D11Texture2D _sharedTex;
    private static KeyedMutexRaw _ownerMutex;
    private static bool _sharedReady;
    private static bool _sharedFailed;
    private static bool _canvasDirty;    // Pass A produced canvas content not yet copied

    // Pass A calls this after drawing new canvas content; LaneCopy consumes
    // it once, so no copy happens on ticks where Pass A was gated off.
    internal static void MarkCanvasDirty() => _canvasDirty = true;

    // Main thread (device1 ctx), once per new canvas frame. A busy mutex
    // just leaves the shared texture at the previous frame (dirty stays set
    // and the next lane window retries).
    internal static void LaneCopy(RenderWindow w)
    {
        if (_sharedFailed) return;
        if (_slices.Count > 0)
        {
            // Per-slice mode: copy this window's slice into its own shared
            // texture (its own mutex - never contends with other windows).
            SliceResources s = SliceOf(w);
            if (s == null || s.SharedTex == null || !s.Dirty) return;
            if (s.OwnerMutex.AcquireSync(0, 16) != 0)
                return;
            try
            {
                _ctx.CopyResource(s.SharedTex, s.RawTex);
                _ctx.Flush();
                s.Dirty = false;
            }
            finally
            {
                s.OwnerMutex.ReleaseSync(0);
            }
            return;
        }
        if (_sharedTex == null || !_canvasDirty) return;
        if (_ownerMutex.AcquireSync(0, 16) != 0)
            return;
        try
        {
            _ctx.CopyResource(_sharedTex, _canvasTex2d);
            _ctx.Flush();
            _canvasDirty = false;
        }
        finally
        {
            _ownerMutex.ReleaseSync(0);
        }
    }

    // One-time: capability probe + the shared texture(s) on device1.
    // Per-slice mode: every window gets its OWN shared slice texture + keyed
    // mutex. Legacy: one shared canvas. Capability probe FIRST (some drivers
    // do not expose IDXGIResource on a MISC_SHARED_KEYEDMUTEX texture); any
    // failure is logged and lanes are disabled instead of killing the
    // screensaver.
    private static bool _laneProbed;

    internal static bool EnsureLaneShared(RenderWindow w)
    {
        if (_sharedFailed) return false;
        try
        {
            if (!_laneProbed)
            {
                var probeDesc = new D3D.Texture2DDescription
                {
                    Width = 4, Height = 4, MipLevels = 1, ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = D3D.ResourceUsage.Default,
                    BindFlags = D3D.BindFlags.ShaderResource,
                    CPUAccessFlags = D3D.CpuAccessFlags.None,
                    MiscFlags = D3D.ResourceOptionFlags.SharedKeyedMutex,
                };
                using (var probe = _dev.CreateTexture2D(probeDesc))
                {
                    var pres = QIResourceRaw(probe); // throws on unsupported drivers
                    pres.GetSharedHandle(out _);
                    Marshal.FinalReleaseComObject((object) pres);
                }
                _laneProbed = true;
            }

            if (_slices.Count > 0)
            {
                SliceResources s = SliceOf(w);
                if (s == null) return false; // SliceEmpty - nothing to share
                if (s.SharedTex != null) return true;
                var sliceDesc = s.RawTex.Description;
                sliceDesc.MiscFlags = D3D.ResourceOptionFlags.SharedKeyedMutex
                    | D3D.ResourceOptionFlags.SharedNTHandle;
                s.SharedTex = _dev.CreateTexture2D(sliceDesc);
                s.OwnerMutex = QIKeyedMutex(s.SharedTex);
                s.Dirty = true;
                Log.W($"Shared slice ready ({w.Bounds.Size}): {sliceDesc.Width}x{sliceDesc.Height} via keyed mutex (device1 side)");
                return true;
            }

            if (_sharedReady) return true;
            var cd = _canvasTex2d.Description;
            Log.W($"Canvas desc for sharing: {cd.Width}x{cd.Height} fmt={cd.Format} mip={cd.MipLevels} arr={cd.ArraySize} msaa={cd.SampleDescription.Count}/{cd.SampleDescription.Quality} bind={cd.BindFlags} misc={cd.MiscFlags} usage={cd.Usage}");
            var sdesc = cd;
            sdesc.MiscFlags = D3D.ResourceOptionFlags.SharedKeyedMutex | D3D.ResourceOptionFlags.SharedNTHandle;
            _sharedTex = _dev.CreateTexture2D(sdesc);
            _ownerMutex = QIKeyedMutex(_sharedTex);
            _sharedReady = true;
            Log.W($"Shared lane canvas ready: {cd.Width}x{cd.Height} via keyed mutex (device1 side)");
            return true;
        }
        catch (Exception ex)
        {
            Log.Ex("EnsureLaneShared", ex);
            Log.W("Present lanes DISABLED - falling back to same-device presents");
            _sharedFailed = true;
            CleanupLaneSharedPartials();
            return false;
        }
    }

    // Dispose everything a partial shared-canvas init created, BEFORE the
    // fallback path starts presenting.
    private static void CleanupLaneSharedPartials()
    {
        try { _ownerMutex?.Dispose(); } catch { }
        try { _sharedTex?.Dispose(); } catch { }
        _ownerMutex = null;
        _sharedTex = null;
    }

    // One lane device PER WINDOW: new D3D11 device on the owner's adapter,
    // shared canvas opened on it, blit pipeline built on it. Returns null
    // (caller falls back to the raw path) on any failure.
    internal static LaneContext CreateLaneContext(RenderWindow owner)
    {
        LaneContext lane = new();
        try
        {
            using var dxgiDev = _dev.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDev.GetAdapter();
            SharpGen.Runtime.Result r = D3D.D3D11.D3D11CreateDevice(adapter,
                Vortice.Direct3D.DriverType.Unknown, D3D.DeviceCreationFlags.BgraSupport,
                new[] { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0 },
                out lane.Device);
            if (r.Failure)
                throw new InvalidOperationException($"Lane device creation failed: {r.Code}");
            lane.Context = lane.Device.ImmediateContext;

            // Open this window's shared slice (or the legacy shared canvas).
            D3D.ID3D11Texture2D sharedTex = _slices.Count > 0 ? SliceOf(owner)!.SharedTex : _sharedTex;
            using var res1 = sharedTex.QueryInterface<Vortice.DXGI.IDXGIResource1>();
            IntPtr handle = res1.CreateSharedHandle(null, Vortice.DXGI.SharedResourceFlags.Read | Vortice.DXGI.SharedResourceFlags.Write, null);
            Log.W($"CreateSharedHandle -> handle={handle}");
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException("CreateSharedHandle returned null handle");
            D3D.ID3D11Texture2D laneTex;
            using (var laneDev1 = lane.Device.QueryInterface<D3D.ID3D11Device1>())
            {
                laneTex = laneDev1.OpenSharedResource1<D3D.ID3D11Texture2D>(handle);
            }
            Log.W("OpenSharedResource1 OK");

            lane.Mutex = QIKeyedMutex(laneTex);
            lane.Srv = lane.Device.CreateShaderResourceView(laneTex);

            // Same blit pipeline as device1, compiled/created on this device.
            float blend = owner.ScaleBlend;
            string hlsl = BuildHlsl(blend);
            ReadOnlyMemory<byte> vsCode = Compiler.Compile(hlsl, "VS", "blit.hlsl", "vs_5_0");
            ReadOnlyMemory<byte> psCode = Compiler.Compile(hlsl, "PS", "blit.hlsl", "ps_5_0");
            lane.Vs = lane.Device.CreateVertexShader(vsCode.ToArray(), null);
            lane.Ps = lane.Device.CreatePixelShader(psCode.ToArray(), null);
            lane.Layout = lane.Device.CreateInputLayout(new[]
            {
                new D3D.InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
                new D3D.InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
            }, vsCode.ToArray());
            lane.Ib = lane.Device.CreateBuffer(new uint[] { 0u, 1u, 2u, 0u, 2u, 3u }, D3D.BindFlags.IndexBuffer);
            lane.SamplerLinear = lane.Device.CreateSamplerState(D3D.SamplerDescription.LinearClamp);
            lane.SamplerPoint = lane.Device.CreateSamplerState(D3D.SamplerDescription.PointClamp);

            Log.W($"Lane device ready (adapter {adapter.Description.Description}) - per-window present lane");
            return lane;
        }
        catch (Exception ex)
        {
            Log.Ex("CreateLaneContext", ex);
            lane.Dispose();
            return null;
        }
    }

    internal static D3D.ID3D11Buffer LaneCreateVb(LaneContext lane, VPosUv[] verts)
    {
        return lane.Device.CreateBuffer(Array.ConvertAll(verts, v => v.Data), D3D.BindFlags.VertexBuffer);
    }

    // Present thread (this window's OWN device): acquire mutex, blit this
    // window's slice, release, present. Returns false when the mutex was
    // busy (one stale frame - the next tick's copy is still delivered).
    internal static bool LaneDraw(RenderWindow w)
    {
        LaneContext lane = w.Lane;
        if (lane == null || lane.Mutex == null) return false;
        if (lane.Mutex.AcquireSync(0, 50) != 0)
            return false;
        try
        {
            var ctx = lane.Context;
            // Flip model: the current back buffer must be re-queried every frame.
            using var rtv = CreateCurrentBackbufferRtv(w.LaneSwap, lane.Device);
            ctx.OMSetRenderTargets(rtv, null);
            ctx.RSSetViewport(0f, 0f, w.RawW, w.RawH);
            ctx.IASetInputLayout(lane.Layout);
            ctx.IASetVertexBuffer(0, w.LaneVb, 16, 0);
            ctx.IASetIndexBuffer(lane.Ib, Format.R32_UInt, 0);
            ctx.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
            ctx.VSSetShader(lane.Vs);
            ctx.PSSetShader(lane.Ps);
            ctx.PSSetShaderResources(0, new[] { lane.Srv, lane.Srv });
            ctx.PSSetSamplers(0, new[] { lane.SamplerLinear, lane.SamplerPoint });
            if (w.SliceEmpty)
                ctx.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
            else
                ctx.DrawIndexed(6, 0, 0);
            ctx.Flush();
        }
        finally
        {
            lane.Mutex.ReleaseSync(0);
        }
        return true;
    }

    // Draw this window's slice, then restore the device state Pie expects
    // (OM bound to the canvas RT) - Pie may skip rebinding state it believes
    // is still set.
    internal static void Draw(RenderWindow w)
    {
        // The present thread may be inside Present()/GetBuffer on this very
        // swapchain - touch nothing concurrently; skip this tick if busy.
        if (w.WaitForPresentIdle(8)) return;

        // Flip model: the current back buffer must be re-queried every frame.
        using var rtv = CreateCurrentBackbufferRtv(w.RawSwap);
        _ctx.OMSetRenderTargets(rtv, null);
        _ctx.RSSetViewport(0f, 0f, w.RawW, w.RawH);
        _ctx.IASetInputLayout(_layout);
        _ctx.IASetVertexBuffer(0, w.RawVb, 16, 0);
        _ctx.IASetIndexBuffer(_ib, Format.R32_UInt, 0);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetShader(_ps);
        // Slice mode: this window's own slice RT; legacy: the shared canvas.
        D3D.ID3D11ShaderResourceView srv =
            (w.SliceActive ? SliceOf(w)?.Srv : null) ?? _canvasSrv;
        _ctx.PSSetShaderResources(0, new[] { srv, srv });
        _ctx.PSSetSamplers(0, new[] { _samplerLinear, _samplerPoint });
        if (w.SliceEmpty)
            _ctx.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
        else
            _ctx.DrawIndexed(6, 0, 0);

        _ctx.OMSetRenderTargets(_canvasRtv, null);
        _ctx.RSSetViewport(0f, 0f, _canvasW, _canvasH);
    }
}
