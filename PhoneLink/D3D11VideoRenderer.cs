using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace PhoneLink.Video;

/// <summary>
/// Low-latency Direct3D 11 presenter. Frames are uploaded once to a GPU texture;
/// scaling and saturation are performed by a pixel shader instead of per-pixel CPU work.
/// </summary>
public sealed class D3D11VideoRenderer : IDisposable
{
    private const string ShaderSource = """
        Texture2D VideoFrame : register(t0);
        Texture2DArray<float> LumaPlane : register(t1);
        Texture2DArray<float2> ChromaPlane : register(t2);
        SamplerState VideoSampler : register(s0);
        cbuffer ColorControls : register(b0) { float Saturation; float IsNv12; float FullRange; float Bt601; };

        struct VSOutput { float4 Position : SV_POSITION; float2 UV : TEXCOORD0; };

        VSOutput VS(uint vertexId : SV_VertexID)
        {
            VSOutput output;
            float2 position = vertexId == 0 ? float2(-1.0, -1.0) :
                              vertexId == 1 ? float2(-1.0,  3.0) :
                                              float2( 3.0, -1.0);
            output.Position = float4(position, 0.0, 1.0);
            output.UV = float2((position.x + 1.0) * 0.5, (1.0 - position.y) * 0.5);
            return output;
        }

        float4 PS(VSOutput input) : SV_TARGET
        {
            float3 rgb;
            float alpha = 1.0;
            if (IsNv12 < 0.5)
            {
                float4 color = VideoFrame.Sample(VideoSampler, input.UV);
                rgb = color.rgb;
                alpha = color.a;
            }
            else
            {
                float y = LumaPlane.Sample(VideoSampler, float3(input.UV, 0)).r;
                float2 chroma = ChromaPlane.Sample(VideoSampler, float3(input.UV, 0)).rg;
                float u = chroma.x - 0.5;
                float v = chroma.y - 0.5;
                if (FullRange < 0.5) { y = (y - 0.0627451) * 1.164383; u *= 1.138393; v *= 1.138393; }
                if (Bt601 > 0.5)
                    rgb = float3(y + 1.596027 * v, y - 0.391762 * u - 0.812968 * v, y + 2.017232 * u);
                else
                    rgb = float3(y + 1.792741 * v, y - 0.213249 * u - 0.532909 * v, y + 2.112402 * u);
            }
            float luminance = dot(rgb, float3(0.2126, 0.7152, 0.0722));
            float3 gray = float3(luminance, luminance, luminance);
            return float4(saturate(lerp(gray, rgb, Saturation)), alpha);
        }
        """;

    private readonly object _gate = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11Device3? _device3;
    private readonly Dictionary<(IntPtr Texture, int Slice), (ID3D11ShaderResourceView1 Y, ID3D11ShaderResourceView1 UV)> _nv12Views = new();
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _backBufferView;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11SamplerState? _sampler;
    private ID3D11Buffer? _colorControls;
    private ID3D11Texture2D? _frameTexture;
    private ID3D11ShaderResourceView? _frameView;
    private IntPtr _hwnd;
    private int _clientWidth;
    private int _clientHeight;
    private int _frameWidth;
    private int _frameHeight;
    private int _nv12FrameWidth;
    private int _nv12FrameHeight;
    private float _saturation = 1f;
    private bool _disposed;

    public bool IsInitialized { get { lock (_gate) return _swapChain is not null; } }
    public IntPtr SharedDecodeDevicePointer { get { lock (_gate) return _device3 is not null ? _device?.NativePointer ?? IntPtr.Zero : IntPtr.Zero; } }

    public void Initialize(IntPtr hwnd, int width, int height)
    {
        lock (NativeH264Decoder.SharedD3DContextGate)
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_swapChain is not null) return;
            _hwnd = hwnd;
            _clientWidth = Math.Max(1, width);
            _clientHeight = Math.Max(1, height);

            try
            {
                D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                    out _device!,
                    out _context!).CheckError();
                _device3 = _device.QueryInterface<ID3D11Device3>();
            }
            catch
            {
                _device3?.Dispose();
                _device3 = null;
                _device?.Dispose();
                _context?.Dispose();
                _device = null;
                _context = null;
                D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                    out _device!,
                    out _context!).CheckError();
            }

            using var factory = CreateDXGIFactory1<IDXGIFactory2>();
            var description = new SwapChainDescription1
            {
                Width = (uint)_clientWidth,
                Height = (uint)_clientHeight,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SwapEffect = SwapEffect.FlipDiscard,
                SampleDescription = new SampleDescription(1, 0),
                AlphaMode = AlphaMode.Ignore
            };
            _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, description);
            factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);

            var vs = Compiler.Compile(ShaderSource, "VS", "PhoneLinkVideo.hlsl", "vs_4_0");
            var ps = Compiler.Compile(ShaderSource, "PS", "PhoneLinkVideo.hlsl", "ps_4_0");
            _vertexShader = _device.CreateVertexShader(vs.Span);
            _pixelShader = _device.CreatePixelShader(ps.Span);
            _colorControls = _device.CreateBuffer(new BufferDescription(
                16u, BindFlags.ConstantBuffer, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.None, 0));
            _sampler = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MinLOD = 0,
                MaxLOD = float.MaxValue
            });
            CreateBackBuffer();
        }
    }

    private void CreateBackBuffer()
    {
        using var buffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _backBufferView = _device!.CreateRenderTargetView(buffer);
    }

    public void Resize(int width, int height)
    {
        lock (NativeH264Decoder.SharedD3DContextGate)
        lock (_gate)
        {
            if (_disposed || _swapChain is null) return;
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            if (width == _clientWidth && height == _clientHeight) return;
            _clientWidth = width;
            _clientHeight = height;
            _backBufferView?.Dispose();
            _backBufferView = null;
            _context!.ClearState();
            _swapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            CreateBackBuffer();
        }
    }

    public IDirect3DDevice CreateWinRtCaptureDevice()
    {
        lock (_gate)
        {
            if (_disposed || _device is null) throw new InvalidOperationException("D3D11 renderer is not initialized.");
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var pointer);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            try { return MarshalInterface<IDirect3DDevice>.FromAbi(pointer); }
            finally { Marshal.Release(pointer); }
        }
    }

    /// <summary>Samples a WGC BGRA texture directly on the GPU and applies the color shader.</summary>
    public void PresentCapturedBgraTexture(IntPtr texturePointer, int width, int height)
    {
        lock (NativeH264Decoder.SharedD3DContextGate)
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _device is null || _context is null) return;
            if (texturePointer == IntPtr.Zero || width < 2 || height < 2) return;

            Marshal.AddRef(texturePointer);
            using var texture = new ID3D11Texture2D(texturePointer);
            if (texture.Description.Format != Format.B8G8R8A8_UNorm)
                throw new InvalidOperationException($"Unexpected WGC texture format: {texture.Description.Format}.");
            using var frameView = _device.CreateShaderResourceView(texture);
            var controls = new ColorControls
            {
                Saturation = _saturation,
                IsNv12 = 0f,
                FullRange = 1f,
                Bt601 = 0f
            };
            _context.UpdateSubresource(in controls, _colorControls!, 0, 0, 0, null);
            _context.OMSetRenderTargets(_backBufferView!);
            _context.ClearRenderTargetView(_backBufferView!, new Color4(0f, 0f, 0f, 1f));
            _context.RSSetViewport(CalculateViewport(width, height));
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertexShader);
            _context.PSSetShader(_pixelShader);
            _context.PSSetConstantBuffer(0, _colorControls);
            _context.PSSetShaderResources(0, [frameView, null, null]);
            _context.PSSetSamplers(0, [_sampler!]);
            _context.Draw(3, 0);
            _context.PSUnsetShaderResource(0);
            _swapChain.Present(0, PresentFlags.None);
        }
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    public void SetSaturation(int percent)
    {
        lock (_gate) _saturation = Math.Clamp(percent, 0, 200) / 100f;
    }

    public unsafe void Present(byte[] bgra, int width, int height)
    {
        lock (NativeH264Decoder.SharedD3DContextGate)
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _device is null || _context is null) return;
            if (width < 2 || height < 2 || bgra.Length < checked(width * height * 4)) return;
            EnsureFrameTexture(width, height);

            var uploadStarted = Stopwatch.GetTimestamp();
            fixed (byte* pixels = bgra)
                _context.UpdateSubresource(_frameTexture!, 0, null, (IntPtr)pixels, (uint)(width * 4), 0u);
            DiagnosticLog.Timing("d3d11_upload", Stopwatch.GetTimestamp() - uploadStarted);

            var controls = new ColorControls { Saturation = _saturation, IsNv12 = 0f, FullRange = 1f, Bt601 = 0f };
            _context.UpdateSubresource(in controls, _colorControls!, 0, 0, 0, null);

            _context.OMSetRenderTargets(_backBufferView!);
            _context.ClearRenderTargetView(_backBufferView!, new Color4(0f, 0f, 0f, 1f));

            var viewport = CalculateViewport(width, height);
            _context.RSSetViewport(viewport);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertexShader);
            _context.PSSetShader(_pixelShader);
            _context.PSSetConstantBuffer(0, _colorControls);
            _context.PSSetShaderResources(0, [_frameView, null, null]);
            _context.PSSetSamplers(0, [_sampler!]);
            var presentStarted = Stopwatch.GetTimestamp();
            _context.Draw(3, 0);
            _context.PSUnsetShaderResource(0);
            _swapChain.Present(0, PresentFlags.None);
            DiagnosticLog.Timing("d3d11_draw_present", Stopwatch.GetTimestamp() - presentStarted);
        }
    }

    /// <summary>
    /// Presents an NV12 D3D11VA surface directly from the decoder's shared D3D11 device.
    /// No GPU-to-CPU readback, BGRA conversion, or CPU-to-GPU upload is performed.
    /// The caller must keep the AVFrame alive for the duration of this call.
    /// </summary>
    public void PresentNv12(IntPtr texturePointer, int arraySlice, int width, int height, bool fullRange, bool bt601)
    {
        lock (NativeH264Decoder.SharedD3DContextGate)
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _device is null || _device3 is null || _context is null)
                throw new InvalidOperationException("Общий D3D11 NV12 вывод недоступен.");
            if (texturePointer == IntPtr.Zero || arraySlice < 0 || width < 2 || height < 2)
                throw new ArgumentOutOfRangeException(nameof(texturePointer));

            // D3D11VA may recreate its surface pool when the phone rotates.
            // Never reuse SRVs cached for the previous frame dimensions.
            if (_nv12FrameWidth != width || _nv12FrameHeight != height)
            {
                _context.PSUnsetShaderResource(1);
                _context.PSUnsetShaderResource(2);
                foreach (var cached in _nv12Views.Values)
                {
                    cached.Y.Dispose();
                    cached.UV.Dispose();
                }
                _nv12Views.Clear();
                _nv12FrameWidth = width;
                _nv12FrameHeight = height;
                DiagnosticLog.Event("d3d11_nv12_surface_size_changed", new { width, height });
            }

            var key = (texturePointer, arraySlice);
            if (!_nv12Views.TryGetValue(key, out var views))
            {
                Marshal.AddRef(texturePointer);
                using var texture = new ID3D11Texture2D(texturePointer);
                var yDescription = new ShaderResourceViewDescription1(
                    ShaderResourceViewDimension.Texture2DArray, Format.R8_UNorm,
                    0, 1, (uint)arraySlice, 1, planeSlice: 0);
                var uvDescription = new ShaderResourceViewDescription1(
                    ShaderResourceViewDimension.Texture2DArray, Format.R8G8_UNorm,
                    0, 1, (uint)arraySlice, 1, planeSlice: 1);
                var yView = _device3.CreateShaderResourceView1(texture, yDescription);
                try
                {
                    var uvView = _device3.CreateShaderResourceView1(texture, uvDescription);
                    views = (yView, uvView);
                    _nv12Views.Add(key, views);
                }
                catch
                {
                    yView.Dispose();
                    throw;
                }
            }

            var controls = new ColorControls
            {
                Saturation = _saturation,
                IsNv12 = 1f,
                FullRange = fullRange ? 1f : 0f,
                Bt601 = bt601 ? 1f : 0f
            };
            _context.UpdateSubresource(in controls, _colorControls!, 0, 0, 0, null);
            _context.OMSetRenderTargets(_backBufferView!);
            _context.ClearRenderTargetView(_backBufferView!, new Color4(0f, 0f, 0f, 1f));
            _context.RSSetViewport(CalculateViewport(width, height));
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertexShader);
            _context.PSSetShader(_pixelShader);
            _context.PSSetConstantBuffer(0, _colorControls);
            _context.PSSetShaderResources(0, [null, views.Y, views.UV]);
            _context.PSSetSamplers(0, [_sampler!]);
            _context.Draw(3, 0);
            _context.PSUnsetShaderResource(1);
            _context.PSUnsetShaderResource(2);
            _swapChain.Present(0, PresentFlags.None);
        }
    }

    private Viewport CalculateViewport(int frameWidth, int frameHeight)
    {
        var clientAspect = _clientWidth / (float)_clientHeight;
        var frameAspect = frameWidth / (float)frameHeight;
        if (clientAspect > frameAspect)
        {
            var width = _clientHeight * frameAspect;
            return new Viewport((_clientWidth - width) * 0.5f, 0, width, _clientHeight, 0, 1);
        }
        else
        {
            var height = _clientWidth / frameAspect;
            return new Viewport(0, (_clientHeight - height) * 0.5f, _clientWidth, height, 0, 1);
        }
    }

    private void EnsureFrameTexture(int width, int height)
    {
        if (_frameTexture is not null && width == _frameWidth && height == _frameHeight) return;
        _frameView?.Dispose();
        _frameTexture?.Dispose();
        _frameWidth = width;
        _frameHeight = height;
        _frameTexture = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });
        _frameView = _device.CreateShaderResourceView(_frameTexture);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorControls
    {
        public float Saturation;
        public float IsNv12;
        public float FullRange;
        public float Bt601;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(D3D11VideoRenderer));
    }

    public void Dispose()
    {
        lock (NativeH264Decoder.SharedD3DContextGate)
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _frameView?.Dispose();
            _frameTexture?.Dispose();
            foreach (var views in _nv12Views.Values) { views.Y.Dispose(); views.UV.Dispose(); }
            _nv12Views.Clear();
            _device3?.Dispose();
            _sampler?.Dispose();
            _colorControls?.Dispose();
            _pixelShader?.Dispose();
            _vertexShader?.Dispose();
            _backBufferView?.Dispose();
            _swapChain?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _frameView = null;
            _frameTexture = null;
            _sampler = null;
            _colorControls = null;
            _pixelShader = null;
            _vertexShader = null;
            _backBufferView = null;
            _swapChain = null;
            _context = null;
            _device = null;
        }
    }
}
