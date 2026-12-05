using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using PeakCompanion.UI;
using UnityEngine;
using UnityEngine.Rendering;

namespace PeakCompanion.Visual
{
    /// <summary>
    /// Windows Spout2 共享贴图接收器（零外部原生 DLL，支持 Direct3D 11、Direct3D 12、Vulkan、双显卡与 F6 热重载安全释放）。
    ///
    /// 核心 Spout2 共享内存枚举与 D3D11 OpenSharedResource / ShaderResourceView 链路借鉴并适配自
    /// CloudpunkVR（src/Coo/CooSpout.cs，MIT License, Copyright (c) 2026 Phantivia）。
    /// 针对《PEAK》（Unity 6.3 URP，默认以 Direct3D 12 启动）做了关键跨 API 升级：
    /// - 当游戏运行在 Direct3D 11 且同显卡时：走零拷贝原生 D3D11 ShaderResourceView；
    /// - 当游戏运行在 Direct3D 12 / Vulkan（或双显卡跨 GPU）时：自动启动独立后台线程 + 私有 D3D11 设备
    ///   （自动遍历全部 DXGI 显卡适配器匹配 VTube Studio 所在 GPU）+ 三缓冲无锁异步回读桥接，
    ///   兼容 VTube Studio 的传统 KMT 共享句柄，无需强制改启动项 `-force-d3d11`，对主线程几乎零开销；
    /// - 支持全身透明裁剪（FullBodyTexture）与方形头像裁剪（PortraitTexture）双路离屏 RenderTexture、
    ///   自动 sRGB 色彩匹配与完整的线程/COM 句柄销毁。
    /// </summary>
    public sealed class Spout2Receiver : IDisposable
    {
        private const uint FILE_MAP_READ = 4;
        private const int D3D11_SDK_VERSION = 7;
        private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
        private const uint D3D11_USAGE_STAGING = 3;
        private const uint D3D11_CPU_ACCESS_READ = 0x20000;
        private const uint D3D11_MAP_READ = 1;
        private const int StagingTargetFrameMs = 16; // ~60 FPS 丝滑同步 Live2D（后台线程三缓冲，零阻塞主线程）

        private static readonly Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        private static readonly Guid IID_IDXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");

        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr OpenFileMappingA(uint access, bool inherit, string name);

        [DllImport("kernel32", SetLastError = true)]
        private static extern IntPtr MapViewOfFile(IntPtr map, uint access, uint offHigh, uint offLow, UIntPtr bytes);

        [DllImport("kernel32")]
        private static extern bool UnmapViewOfFile(IntPtr view);

        [DllImport("kernel32")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32")]
        private static extern UIntPtr VirtualQuery(IntPtr address, out MemoryInfo info, UIntPtr length);

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            IntPtr pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryInfo
        {
            public IntPtr BaseAddress, AllocationBase;
            public uint AllocationProtect;
            public UIntPtr RegionSize;
            public uint State, Protect, Type;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Texture2DDesc
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MappedSubresource
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        private struct SenderInfo
        {
            public uint Handle, Width, Height, Format;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetDeviceFn(IntPtr self, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int OpenSharedResourceFn(IntPtr self, IntPtr handle, ref Guid iid, out IntPtr resource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateSrvFn(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr view);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DFn(IntPtr self, ref Texture2DDesc desc, IntPtr initialData, out IntPtr texture);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetDescFn(IntPtr self, out Texture2DDesc desc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MapFn(IntPtr self, IntPtr resource, uint subresource, uint mapType, uint mapFlags, out MappedSubresource mapped);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UnmapFn(IntPtr self, IntPtr resource, uint subresource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseFn(IntPtr self);

        private readonly ManualLogSource _log;

        // 路径 1：Unity 原生 D3D11 零拷贝 SRV 句柄
        private IntPtr _unityD3D11Device;
        private IntPtr _nativeSharedTexture;
        private IntPtr _nativeSrv;

        // 路径 2：跨 API（Direct3D 12 / Vulkan / 双显卡）私有 D3D11 + 后台三缓冲异步回读
        private bool _useStagingBridge;
        private IntPtr _privateDevice;
        private IntPtr _privateContext;
        private IntPtr _privateSharedTexture;
        private IntPtr _stagingTexture;
        private int _stagingBytesPerPixel = 4;
        private Thread _workerThread;
        private volatile bool _workerStop;
        private readonly object _frameLock = new object();
        private byte[] _bufWorker;
        private byte[] _bufReady;
        private byte[] _bufMain;
        private long _frameSeq;
        private long _uploadedSeq;
        private volatile int _workerConsecutiveErrors;

        private uint _shareHandle;
        private float _nextProbeAt;
        private bool _isSourceSrgb;
        private bool _disposed;
        private string _lastLoggedProblem = string.Empty;

        private RenderTexture _fullBodyRt;
        private RenderTexture _portraitRt;
        private Material _copyMaterial;
        private bool _loggedCopyShader;

        // 可调接收与双路裁剪参数
        public string WantedSender = string.Empty;
        public bool FlipY = true;

        public float BodyZoom = 1.15f;
        public float BodyCenterX = 0.50f;
        public float BodyCenterY = 0.50f;
        public float BodyAspect = 0.78f;

        public float PortraitZoom = 1.85f;
        public float PortraitCenterX = 0.50f;
        public float PortraitCenterY = 0.68f;

        public string ActiveSenderName { get; private set; }
        public int SourceWidth { get; private set; }
        public int SourceHeight { get; private set; }
        public uint DxgiFormat { get; private set; }
        public string BridgeModeLabel { get; private set; } = string.Empty;
        public string Problem { get; private set; } = string.Empty;
        public Texture2D SourceTexture { get; private set; }
        public RenderTexture FullBodyTexture => _fullBodyRt;
        public RenderTexture PortraitTexture => _portraitRt;
        public bool IsLive => !_disposed && SourceTexture != null;

        public Spout2Receiver(ManualLogSource log)
        {
            _log = log;
            Problem = Loc.T("尚未开启 Live2D (Spout2) 接收", "Live2D (Spout2) receiver idle");
        }

        private static T VTableSlot<T>(IntPtr comPtr, int index) where T : Delegate
        {
            IntPtr vtable = Marshal.ReadIntPtr(comPtr);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, index * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
        }

        private static void ReleaseCom(ref IntPtr comPtr)
        {
            if (comPtr == IntPtr.Zero) return;
            try
            {
                VTableSlot<ReleaseFn>(comPtr, 2)(comPtr);
            }
            catch { }
            comPtr = IntPtr.Zero;
        }

        public static List<string> ListSenders()
        {
            var list = new List<string>();
            if (Application.platform != RuntimePlatform.WindowsPlayer &&
                Application.platform != RuntimePlatform.WindowsEditor)
            {
                return list;
            }

            IntPtr map = IntPtr.Zero;
            IntPtr view = IntPtr.Zero;
            try
            {
                map = OpenFileMappingA(FILE_MAP_READ, false, "SpoutSenderNames");
                if (map == IntPtr.Zero) return list;
                view = MapViewOfFile(map, FILE_MAP_READ, 0, 0, UIntPtr.Zero);
                if (view == IntPtr.Zero) return list;

                VirtualQuery(view, out MemoryInfo info, (UIntPtr)Marshal.SizeOf<MemoryInfo>());
                long regionSize = (long)info.RegionSize.ToUInt64();
                long maxScan = Math.Min(regionSize, 256L * 128L);
                byte[] buf = new byte[256];

                for (long off = 0; off + 256 <= maxScan; off += 256)
                {
                    Marshal.Copy(new IntPtr(view.ToInt64() + off), buf, 0, 256);
                    int len = Array.IndexOf(buf, (byte)0);
                    if (len <= 0) break;
                    string name = Encoding.Default.GetString(buf, 0, len);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        list.Add(name);
                    }
                }
            }
            catch { }
            finally
            {
                if (view != IntPtr.Zero) UnmapViewOfFile(view);
                if (map != IntPtr.Zero) CloseHandle(map);
            }

            return list;
        }

        public static string GetDefaultActiveSender()
        {
            IntPtr map = IntPtr.Zero;
            IntPtr view = IntPtr.Zero;
            try
            {
                map = OpenFileMappingA(FILE_MAP_READ, false, "ActiveSenderName");
                if (map == IntPtr.Zero) return null;
                view = MapViewOfFile(map, FILE_MAP_READ, 0, 0, (UIntPtr)256);
                if (view == IntPtr.Zero) return null;
                byte[] buf = new byte[256];
                Marshal.Copy(view, buf, 0, 256);
                int len = Array.IndexOf(buf, (byte)0);
                return len > 0 ? Encoding.Default.GetString(buf, 0, len) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (view != IntPtr.Zero) UnmapViewOfFile(view);
                if (map != IntPtr.Zero) CloseHandle(map);
            }
        }

        private static bool ReadSenderInfo(string name, out SenderInfo info)
        {
            info = default;
            if (string.IsNullOrEmpty(name)) return false;

            IntPtr map = IntPtr.Zero;
            IntPtr view = IntPtr.Zero;
            try
            {
                map = OpenFileMappingA(FILE_MAP_READ, false, name);
                if (map == IntPtr.Zero) return false;
                view = MapViewOfFile(map, FILE_MAP_READ, 0, 0, (UIntPtr)20);
                if (view == IntPtr.Zero) return false;

                info.Handle = (uint)Marshal.ReadInt32(view, 0);
                info.Width = (uint)Marshal.ReadInt32(view, 4);
                info.Height = (uint)Marshal.ReadInt32(view, 8);
                info.Format = (uint)Marshal.ReadInt32(view, 12);
                return info.Handle != 0 && info.Width > 0 && info.Height > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (view != IntPtr.Zero) UnmapViewOfFile(view);
                if (map != IntPtr.Zero) CloseHandle(map);
            }
        }

        public void ForceRefresh()
        {
            _nextProbeAt = 0f;
            _lastLoggedProblem = string.Empty;
        }

        public void UpdateConnection(bool wanted)
        {
            if (_disposed) return;

            if (!wanted)
            {
                if (IsLive) CloseConnection(Loc.T("已暂停接收", "Receiver paused"));
                return;
            }

            if (Application.platform != RuntimePlatform.WindowsPlayer &&
                Application.platform != RuntimePlatform.WindowsEditor)
            {
                SetProblemOnce(Loc.T("Spout2 仅支持 Windows 平台。", "Spout2 is only supported on Windows."));
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextProbeAt) return;
            _nextProbeAt = now + 1.0f;

            try
            {
                string picked = PickSenderName();
                if (string.IsNullOrEmpty(picked))
                {
                    if (IsLive) CloseConnection(Loc.T("Spout2 发送端已关闭", "Spout2 sender closed"));
                    SetProblemOnce(string.IsNullOrWhiteSpace(WantedSender)
                        ? Loc.T("未检测到 Spout2 发送端（请在 VTube Studio 设置中开启「启用 Spout2」）",
                                "No Spout2 sender detected (enable Spout2 output in VTube Studio)")
                        : Loc.F("未找到指定 Spout2 发送端「{0}」", "Spout2 sender '{0}' not found", WantedSender.Trim()));
                    return;
                }

                if (!ReadSenderInfo(picked, out SenderInfo info))
                {
                    if (IsLive) CloseConnection(Loc.T("无法读取发送端信息", "Cannot read sender info"));
                    SetProblemOnce(Loc.F("无法读取 Spout2 发送端「{0}」共享信息", "Failed reading Spout2 sender '{0}'", picked));
                    return;
                }

                // 若后台回读线程连续报错（如设备重置/发送端重启），主动重连
                bool workerHealthy = !_useStagingBridge || _workerConsecutiveErrors < 12;
                if (IsLive &&
                    workerHealthy &&
                    string.Equals(picked, ActiveSenderName, StringComparison.Ordinal) &&
                    info.Handle == _shareHandle &&
                    (int)info.Width == SourceWidth &&
                    (int)info.Height == SourceHeight)
                {
                    return;
                }

                OpenSender(picked, info);
            }
            catch (Exception ex)
            {
                CloseConnection(ex.Message);
                SetProblemOnce(ex.Message);
            }
        }

        private void SetProblemOnce(string msg)
        {
            Problem = msg ?? string.Empty;
            if (!string.IsNullOrEmpty(Problem) && !string.Equals(Problem, _lastLoggedProblem, StringComparison.Ordinal))
            {
                _lastLoggedProblem = Problem;
                _log?.LogWarning($"[Spout2] {Problem}");
            }
        }

        private string PickSenderName()
        {
            List<string> senders = ListSenders();
            if (senders.Count == 0) return null;

            string wanted = (WantedSender ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(wanted))
            {
                for (int i = 0; i < senders.Count; i++)
                {
                    if (string.Equals(senders[i], wanted, StringComparison.OrdinalIgnoreCase))
                        return senders[i];
                }
                return null;
            }

            for (int i = 0; i < senders.Count; i++)
            {
                if (senders[i].IndexOf("VTube", StringComparison.OrdinalIgnoreCase) >= 0)
                    return senders[i];
            }

            string active = GetDefaultActiveSender();
            if (!string.IsNullOrEmpty(active) && senders.Contains(active))
                return active;

            return senders[0];
        }

        private IntPtr EnsureUnityD3D11Device()
        {
            if (_unityD3D11Device != IntPtr.Zero) return _unityD3D11Device;

            Texture2D probe = new Texture2D(4, 4, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            try
            {
                probe.Apply(false, false);
                IntPtr native = probe.GetNativeTexturePtr();
                if (native == IntPtr.Zero)
                {
                    throw new InvalidOperationException(Loc.T(
                        "无法获取 Unity 的 D3D11 设备指针",
                        "Unable to acquire Unity D3D11 device pointer"));
                }
                VTableSlot<GetDeviceFn>(native, 3)(native, out _unityD3D11Device);
                if (_unityD3D11Device == IntPtr.Zero)
                {
                    throw new InvalidOperationException(Loc.T(
                        "GetDevice 返回空指针",
                        "ID3D11DeviceChild::GetDevice returned null"));
                }
                _log?.LogInfo($"[Spout2] Unity D3D11 device=0x{_unityD3D11Device.ToInt64():X}, colorSpace={QualitySettings.activeColorSpace}, gpu={SystemInfo.graphicsDeviceName}");
                return _unityD3D11Device;
            }
            finally
            {
                UnityEngine.Object.Destroy(probe);
            }
        }

        private static bool ResolveUnityTextureFormat(uint dxgiFormat, out TextureFormat unityFmt, out bool isSrgb, out int bytesPerPixel)
        {
            switch (dxgiFormat)
            {
                case 28: // DXGI_FORMAT_R8G8B8A8_UNORM
                    unityFmt = TextureFormat.RGBA32;
                    isSrgb = false;
                    bytesPerPixel = 4;
                    return true;
                case 29: // DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
                    unityFmt = TextureFormat.RGBA32;
                    isSrgb = true;
                    bytesPerPixel = 4;
                    return true;
                case 87: // DXGI_FORMAT_B8G8R8A8_UNORM
                case 88: // DXGI_FORMAT_B8G8R8X8_UNORM
                    unityFmt = TextureFormat.BGRA32;
                    isSrgb = false;
                    bytesPerPixel = 4;
                    return true;
                case 91: // DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
                case 93: // DXGI_FORMAT_B8G8R8X8_UNORM_SRGB
                    unityFmt = TextureFormat.BGRA32;
                    isSrgb = true;
                    bytesPerPixel = 4;
                    return true;
                case 10: // DXGI_FORMAT_R16G16B16A16_FLOAT
                    unityFmt = TextureFormat.RGBAHalf;
                    isSrgb = false;
                    bytesPerPixel = 8;
                    return true;
                default:
                    unityFmt = TextureFormat.BGRA32;
                    isSrgb = false;
                    bytesPerPixel = 4;
                    return false;
            }
        }

        private void OpenSender(string senderName, SenderInfo info)
        {
            CloseConnection(null);

            // 若游戏本身以 Direct3D 11 运行，先尝试零拷贝原生 SRV；
            // 若命中双显卡 0x80070057 或游戏运行在 Direct3D 12 / Vulkan，则自动无缝切换至私有 D3D11 跨 API 异步回读桥接！
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11)
            {
                if (TryOpenSenderNativeD3D11(senderName, info, out bool crossGpuFallback))
                {
                    return;
                }
                if (crossGpuFallback)
                {
                    _log?.LogInfo($"[Spout2] Unity D3D11 同卡直连返回跨显卡错误，自动切换至跨显卡私有 D3D11 异步桥接…");
                }
            }

            OpenSenderStagingBridge(senderName, info);
        }

        private bool TryOpenSenderNativeD3D11(string senderName, SenderInfo info, out bool crossGpuFallback)
        {
            crossGpuFallback = false;
            IntPtr dev = EnsureUnityD3D11Device();
            Guid iid = IID_ID3D11Texture2D;
            IntPtr shareHandlePtr = new IntPtr(unchecked((long)(ulong)info.Handle));

            int hr = VTableSlot<OpenSharedResourceFn>(dev, 28)(dev, shareHandlePtr, ref iid, out _nativeSharedTexture);
            if (hr < 0 || _nativeSharedTexture == IntPtr.Zero)
            {
                if (hr == unchecked((int)0x80070057))
                {
                    crossGpuFallback = true;
                    return false;
                }
                throw new InvalidOperationException(Loc.F(
                    "打开「{0}」Spout2 共享贴图失败 (HRESULT 0x{1:X8})",
                    "OpenSharedResource failed for '{0}' (HRESULT 0x{1:X8})",
                    senderName, hr));
            }

            VTableSlot<GetDescFn>(_nativeSharedTexture, 10)(_nativeSharedTexture, out Texture2DDesc desc);
            hr = VTableSlot<CreateSrvFn>(dev, 7)(dev, _nativeSharedTexture, IntPtr.Zero, out _nativeSrv);
            if (hr < 0 || _nativeSrv == IntPtr.Zero)
            {
                ReleaseCom(ref _nativeSharedTexture);
                throw new InvalidOperationException(Loc.F(
                    "创建 Spout2 着色器资源视图失败（DXGI 格式 {0}，0x{1:X8}）",
                    "CreateShaderResourceView failed (DXGI format {0}, 0x{1:X8})",
                    desc.Format, hr));
            }

            ResolveUnityTextureFormat(desc.Format, out TextureFormat unityFmt, out _isSourceSrgb, out _);

            SourceTexture = Texture2D.CreateExternalTexture(
                (int)desc.Width,
                (int)desc.Height,
                unityFmt,
                false,
                false,
                _nativeSrv);
            SourceTexture.wrapMode = TextureWrapMode.Clamp;
            SourceTexture.filterMode = FilterMode.Bilinear;
            SourceTexture.ignoreMipmapLimit = true;
            SourceTexture.anisoLevel = 4;
            SourceTexture.hideFlags = HideFlags.DontUnloadUnusedAsset;

            _useStagingBridge = false;
            _shareHandle = info.Handle;
            ActiveSenderName = senderName;
            SourceWidth = (int)desc.Width;
            SourceHeight = (int)desc.Height;
            DxgiFormat = desc.Format;
            BridgeModeLabel = Loc.T("D3D11 零拷贝", "D3D11 Zero-Copy");
            Problem = string.Empty;
            _lastLoggedProblem = string.Empty;

            _log?.LogInfo($"[Spout2] 已接入发送端 '{senderName}' ({SourceWidth}x{SourceHeight}, DXGI={DxgiFormat}, sRGB={_isSourceSrgb}, 模式=D3D11零拷贝)");
            return true;
        }

        /// <summary>
        /// 跨图形 API / 跨显卡通用桥接（适配 Unity 6 默认 Direct3D 12、Vulkan 及双显卡笔记本）：
        /// 枚举全部 DXGI 显卡适配器，找到 VTube Studio 共享句柄所在的真实 GPU，
        /// 创建私有 D3D11 设备 + D3D11_USAGE_STAGING 暂存纹理，并由独立后台线程以三缓冲无锁异步回读。
        /// </summary>
        private void OpenSenderStagingBridge(string senderName, SenderInfo info)
        {
            Guid factoryGuid = IID_IDXGIFactory1;
            int fhr = CreateDXGIFactory1(ref factoryGuid, out IntPtr factory);
            if (fhr < 0 || factory == IntPtr.Zero)
            {
                throw new InvalidOperationException(Loc.F(
                    "初始化 DXGI 工厂失败 (HRESULT 0x{0:X8})",
                    "CreateDXGIFactory1 failed (HRESULT 0x{0:X8})",
                    fhr));
            }

            IntPtr foundDev = IntPtr.Zero;
            IntPtr foundCtx = IntPtr.Zero;
            IntPtr foundShared = IntPtr.Zero;
            int foundAdapterIdx = -1;
            int lastHr = 0;

            try
            {
                IntPtr shareHandlePtr = new IntPtr(unchecked((long)(ulong)info.Handle));
                EnumAdapters1Fn enumAdapters = VTableSlot<EnumAdapters1Fn>(factory, 12);

                for (uint idx = 0; idx < 8; idx++)
                {
                    int ehr = enumAdapters(factory, idx, out IntPtr adapter);
                    if (ehr < 0 || adapter == IntPtr.Zero) break;

                    IntPtr dev = IntPtr.Zero;
                    IntPtr ctx = IntPtr.Zero;
                    try
                    {
                        int dhr = D3D11CreateDevice(
                            adapter,
                            D3D_DRIVER_TYPE_UNKNOWN,
                            IntPtr.Zero,
                            0,
                            IntPtr.Zero,
                            0,
                            D3D11_SDK_VERSION,
                            out dev,
                            out _,
                            out ctx);
                        if (dhr < 0 || dev == IntPtr.Zero || ctx == IntPtr.Zero)
                        {
                            lastHr = dhr;
                            continue;
                        }

                        Guid texGuid = IID_ID3D11Texture2D;
                        int ohr = VTableSlot<OpenSharedResourceFn>(dev, 28)(dev, shareHandlePtr, ref texGuid, out IntPtr sharedTex);
                        if (ohr >= 0 && sharedTex != IntPtr.Zero)
                        {
                            foundDev = dev;
                            foundCtx = ctx;
                            foundShared = sharedTex;
                            foundAdapterIdx = (int)idx;
                            dev = IntPtr.Zero;
                            ctx = IntPtr.Zero;
                            break;
                        }
                        lastHr = ohr;
                    }
                    finally
                    {
                        ReleaseCom(ref ctx);
                        ReleaseCom(ref dev);
                        ReleaseCom(ref adapter);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref factory);
            }

            if (foundDev == IntPtr.Zero || foundCtx == IntPtr.Zero || foundShared == IntPtr.Zero)
            {
                throw new InvalidOperationException(Loc.F(
                    "已枚举全部显卡但无法打开「{0}」Spout2 共享贴图（句柄 0x{1:X8}，HRESULT 0x{2:X8}）。请确认 VTube Studio 已开启 Spout2 输出且未崩溃。",
                    "Failed to open Spout2 shared texture '{0}' on any GPU adapter (handle 0x{1:X8}, HRESULT 0x{2:X8}).",
                    senderName, info.Handle, lastHr));
            }

            VTableSlot<GetDescFn>(foundShared, 10)(foundShared, out Texture2DDesc desc);
            ResolveUnityTextureFormat(desc.Format, out TextureFormat unityFmt, out bool isSrgb, out int bpp);

            var stagingDesc = new Texture2DDesc
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleCount = 1,
                SampleQuality = 0,
                Usage = D3D11_USAGE_STAGING,
                BindFlags = 0,
                CpuAccessFlags = D3D11_CPU_ACCESS_READ,
                MiscFlags = 0
            };

            int shr = VTableSlot<CreateTexture2DFn>(foundDev, 5)(foundDev, ref stagingDesc, IntPtr.Zero, out IntPtr stagingTex);
            if (shr < 0 || stagingTex == IntPtr.Zero)
            {
                ReleaseCom(ref foundShared);
                ReleaseCom(ref foundCtx);
                ReleaseCom(ref foundDev);
                throw new InvalidOperationException(Loc.F(
                    "创建 Spout2 跨 API 暂存纹理失败（{0}×{1}, DXGI={2}, 0x{3:X8}）",
                    "CreateTexture2D staging failed ({0}x{1}, DXGI={2}, 0x{3:X8})",
                    desc.Width, desc.Height, desc.Format, shr));
            }

            int byteSize = checked((int)desc.Width * (int)desc.Height * bpp);
            _bufWorker = new byte[byteSize];
            _bufReady = new byte[byteSize];
            _bufMain = new byte[byteSize];
            _frameSeq = 0;
            _uploadedSeq = 0;
            _workerConsecutiveErrors = 0;

            _privateDevice = foundDev;
            _privateContext = foundCtx;
            _privateSharedTexture = foundShared;
            _stagingTexture = stagingTex;
            _stagingBytesPerPixel = bpp;
            _isSourceSrgb = isSrgb;

            // 创建标准 Unity Texture2D（兼容 D3D12 / Vulkan / D3D11）：
            // UNORM 源使用 linear=true 保留原始 sRGB 字节值，交由 CopyCropToRt 的 GL.sRGBWrite=false 原样落入 sRGB RT
            SourceTexture = new Texture2D((int)desc.Width, (int)desc.Height, unityFmt, false, !isSrgb)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                ignoreMipmapLimit = true,
                anisoLevel = 4,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            SourceTexture.Apply(false, false);

            _useStagingBridge = true;
            _shareHandle = info.Handle;
            ActiveSenderName = senderName;
            SourceWidth = (int)desc.Width;
            SourceHeight = (int)desc.Height;
            DxgiFormat = desc.Format;
            BridgeModeLabel = Loc.F(
                "{0} 跨 API 异步桥接 (GPU#{1})",
                "{0} Cross-API Async Bridge (GPU#{1})",
                SystemInfo.graphicsDeviceType, foundAdapterIdx);
            Problem = string.Empty;
            _lastLoggedProblem = string.Empty;

            _workerStop = false;
            int capW = (int)desc.Width;
            int capH = (int)desc.Height;
            _workerThread = new Thread(() => StagingCaptureLoop(capW, capH, bpp))
            {
                Name = "PeakCompanion-Spout2Bridge",
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.BelowNormal
            };
            _workerThread.Start();

            _log?.LogInfo(
                $"[Spout2] 已通过跨 API 异步桥接接入发送端 '{senderName}' ({SourceWidth}x{SourceHeight}, DXGI={DxgiFormat}, sRGB={_isSourceSrgb}, 游戏API={SystemInfo.graphicsDeviceType}, 采集GPU=#{foundAdapterIdx})");
        }

        private void StagingCaptureLoop(int width, int height, int bpp)
        {
            CopyResourceFn copyResource = VTableSlot<CopyResourceFn>(_privateContext, 47);
            MapFn mapFn = VTableSlot<MapFn>(_privateContext, 14);
            UnmapFn unmapFn = VTableSlot<UnmapFn>(_privateContext, 15);
            int rowBytes = width * bpp;
            int totalBytes = rowBytes * height;

            while (!_workerStop)
            {
                int tickStart = Environment.TickCount;
                try
                {
                    copyResource(_privateContext, _stagingTexture, _privateSharedTexture);
                    int hr = mapFn(_privateContext, _stagingTexture, 0, D3D11_MAP_READ, 0, out MappedSubresource mapped);
                    if (hr >= 0 && mapped.pData != IntPtr.Zero)
                    {
                        try
                        {
                            byte[] dst = _bufWorker;
                            if (dst != null && dst.Length >= totalBytes)
                            {
                                if (mapped.RowPitch == (uint)rowBytes)
                                {
                                    Marshal.Copy(mapped.pData, dst, 0, totalBytes);
                                }
                                else if (mapped.RowPitch >= (uint)rowBytes)
                                {
                                    long baseAddr = mapped.pData.ToInt64();
                                    long pitch = mapped.RowPitch;
                                    for (int y = 0; y < height; y++)
                                    {
                                        Marshal.Copy(new IntPtr(baseAddr + y * pitch), dst, y * rowBytes, rowBytes);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            unmapFn(_privateContext, _stagingTexture, 0);
                        }

                        lock (_frameLock)
                        {
                            byte[] tmp = _bufReady;
                            _bufReady = _bufWorker;
                            _bufWorker = tmp;
                            _frameSeq++;
                        }
                        _workerConsecutiveErrors = 0;
                    }
                    else
                    {
                        _workerConsecutiveErrors++;
                    }
                }
                catch
                {
                    _workerConsecutiveErrors++;
                }

                // 60 FPS 平滑节拍，分片休眠确保 F6 卸载/切换时毫秒级响应退出
                int elapsed = unchecked(Environment.TickCount - tickStart);
                int remain = StagingTargetFrameMs - elapsed;
                while (remain > 0 && !_workerStop)
                {
                    int step = remain > 6 ? 6 : remain;
                    Thread.Sleep(step);
                    remain -= step;
                }
            }
        }

        private void StopStagingWorkerAndRelease()
        {
            _workerStop = true;
            Thread th = _workerThread;
            _workerThread = null;
            if (th != null)
            {
                try { th.Join(500); } catch { }
            }

            ReleaseCom(ref _stagingTexture);
            ReleaseCom(ref _privateSharedTexture);
            ReleaseCom(ref _privateContext);
            ReleaseCom(ref _privateDevice);

            lock (_frameLock)
            {
                _bufWorker = null;
                _bufReady = null;
                _bufMain = null;
                _frameSeq = 0;
                _uploadedSeq = 0;
            }
            _useStagingBridge = false;
            _workerConsecutiveErrors = 0;
        }

        public void CloseConnection(string reason)
        {
            StopStagingWorkerAndRelease();

            if (SourceTexture != null)
            {
                UnityEngine.Object.Destroy(SourceTexture);
                SourceTexture = null;
            }
            ReleaseCom(ref _nativeSrv);
            ReleaseCom(ref _nativeSharedTexture);
            _shareHandle = 0;
            SourceWidth = 0;
            SourceHeight = 0;
            DxgiFormat = 0;
            BridgeModeLabel = string.Empty;

            if (reason != null)
            {
                Problem = reason;
                if (!string.IsNullOrEmpty(ActiveSenderName))
                {
                    _log?.LogInfo($"[Spout2] 已断开 '{ActiveSenderName}'：{reason}");
                }
                ActiveSenderName = null;
            }
        }

        public Rect ComputeBodyCropUv()
        {
            float frameAspect = SourceHeight > 0 ? (float)SourceWidth / SourceHeight : 16f / 9f;
            float aspect = Mathf.Clamp(BodyAspect, 0.35f, 1.8f);
            float h = 1f / Mathf.Clamp(BodyZoom, 0.4f, 5.0f);
            float w = h * aspect / frameAspect;
            return new Rect(BodyCenterX - w * 0.5f, BodyCenterY - h * 0.5f, w, h);
        }

        public Rect ComputePortraitCropUv()
        {
            float frameAspect = SourceHeight > 0 ? (float)SourceWidth / SourceHeight : 16f / 9f;
            float h = 1f / Mathf.Clamp(PortraitZoom, 0.5f, 6.0f);
            float w = h / frameAspect;
            return new Rect(PortraitCenterX - w * 0.5f, PortraitCenterY - h * 0.5f, w, h);
        }

        public void RenderCrops(bool renderFullBody, bool renderPortrait)
        {
            if (!IsLive) return;

            if (_useStagingBridge)
            {
                UploadLatestStagingFrame();
            }

            if (renderFullBody)
            {
                float safeAspect = Mathf.Clamp(BodyAspect, 0.35f, 1.8f);
                // 匹配源分辨率高度（720p/1080p 原生锐利不降采），避免二次缩放发糊
                int targetH = Mathf.Clamp(SourceHeight > 0 ? SourceHeight : 720, 512, 1080);
                int targetW = Mathf.Clamp(Mathf.RoundToInt(targetH * safeAspect), 256, 1440);
                EnsureRenderTexture(ref _fullBodyRt, targetW, targetH, "PeakCompanion_SpoutBody");
                CopyCropToRt(_fullBodyRt, ComputeBodyCropUv());
            }

            if (renderPortrait)
            {
                EnsureRenderTexture(ref _portraitRt, 384, 384, "PeakCompanion_SpoutPortrait");
                CopyCropToRt(_portraitRt, ComputePortraitCropUv());
            }
        }

        private void UploadLatestStagingFrame()
        {
            if (SourceTexture == null) return;
            bool hasNewFrame = false;
            lock (_frameLock)
            {
                if (_bufReady != null && _bufMain != null && _frameSeq != _uploadedSeq)
                {
                    byte[] tmp = _bufMain;
                    _bufMain = _bufReady;
                    _bufReady = tmp;
                    _uploadedSeq = _frameSeq;
                    hasNewFrame = true;
                }
            }

            if (hasNewFrame && _bufMain != null)
            {
                SourceTexture.LoadRawTextureData(_bufMain);
                SourceTexture.Apply(false, false);
            }
        }

        private static void EnsureRenderTexture(ref RenderTexture rt, int w, int h, string name)
        {
            if (rt != null && rt.width == w && rt.height == h && rt.IsCreated())
                return;

            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                rt = null;
            }

            rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = name,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                useMipMap = false,
                autoGenerateMips = false,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            rt.Create();
        }

        private Material EnsureCopyMaterial()
        {
            if (_copyMaterial != null) return _copyMaterial;

            string[] candidates =
            {
                "Hidden/BlitCopy",
                "UI/Default",
                "Sprites/Default"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                Shader sh = Shader.Find(candidates[i]);
                if (sh == null) continue;
                _copyMaterial = new Material(sh) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                if (_copyMaterial.HasProperty("_Color")) _copyMaterial.SetColor("_Color", Color.white);
                _copyMaterial.mainTextureScale = Vector2.one;
                _copyMaterial.mainTextureOffset = Vector2.zero;
                if (!_loggedCopyShader)
                {
                    _loggedCopyShader = true;
                    _log?.LogInfo($"[Spout2] 离屏裁剪拷贝着色器：{sh.name}");
                }
                return _copyMaterial;
            }
            return null;
        }

        private void CopyCropToRt(RenderTexture target, Rect uv)
        {
            if (target == null || SourceTexture == null) return;
            Material mat = EnsureCopyMaterial();
            if (mat == null) return;

            RenderTexture prevRt = RenderTexture.active;
            bool prevSrgb = GL.sRGBWrite;
            try
            {
                RenderTexture.active = target;
                // 若发送端 DXGI 为 UNORM（非 _SRGB），读出的是原始 sRGB 字节值，关闭 sRGBWrite 原样落入 sRGB RT，防止二次伽马发白
                GL.sRGBWrite = _isSourceSrgb;
                GL.Clear(false, true, Color.clear);

                if (uv.width <= 0.0001f || uv.height <= 0.0001f) return;

                // 仅绘制落入 [0,1] 源贴图范围内的有效子矩形，越界处保持全透明，绝不拉扯边线像素
                float su0 = Mathf.Clamp01(uv.xMin);
                float su1 = Mathf.Clamp01(uv.xMax);
                float sv0 = Mathf.Clamp01(uv.yMin);
                float sv1 = Mathf.Clamp01(uv.yMax);
                if (su1 <= su0 || sv1 <= sv0) return;

                float dx0 = (su0 - uv.xMin) / uv.width;
                float dx1 = (su1 - uv.xMin) / uv.width;
                float dy0 = (sv0 - uv.yMin) / uv.height;
                float dy1 = (sv1 - uv.yMin) / uv.height;

                float tv0 = FlipY ? 1f - sv0 : sv0;
                float tv1 = FlipY ? 1f - sv1 : sv1;

                mat.mainTexture = SourceTexture;
                if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", SourceTexture);

                GL.PushMatrix();
                GL.LoadOrtho();
                mat.SetPass(0);
                GL.Begin(GL.QUADS);
                GL.Color(Color.white);
                GL.TexCoord2(su0, tv0); GL.Vertex3(dx0, dy0, 0f);
                GL.TexCoord2(su0, tv1); GL.Vertex3(dx0, dy1, 0f);
                GL.TexCoord2(su1, tv1); GL.Vertex3(dx1, dy1, 0f);
                GL.TexCoord2(su1, tv0); GL.Vertex3(dx1, dy0, 0f);
                GL.End();
                GL.PopMatrix();
            }
            finally
            {
                GL.sRGBWrite = prevSrgb;
                RenderTexture.active = prevRt;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            CloseConnection(null);
            ReleaseCom(ref _unityD3D11Device);

            if (_fullBodyRt != null)
            {
                _fullBodyRt.Release();
                UnityEngine.Object.Destroy(_fullBodyRt);
                _fullBodyRt = null;
            }
            if (_portraitRt != null)
            {
                _portraitRt.Release();
                UnityEngine.Object.Destroy(_portraitRt);
                _portraitRt = null;
            }
            if (_copyMaterial != null)
            {
                UnityEngine.Object.Destroy(_copyMaterial);
                _copyMaterial = null;
            }
        }
    }
}
