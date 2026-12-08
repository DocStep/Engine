using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Core;
using Silk.NET.Core.Contexts;
using Silk.NET.Core.Native;
using Silk.NET.OpenGL;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using Silk.NET.Maths;
using Silk.NET.Windowing;
using Buffer = Silk.NET.Vulkan.Buffer;
using Image = Silk.NET.Vulkan.Image;
using Queue = Silk.NET.Vulkan.Queue;
using Sampler = Silk.NET.Vulkan.Sampler;

namespace Engine.Graphics;

/// <summary>
/// Vulkan implementation of <see cref="Gfx"/>: emulates the OpenGL subset the engine uses on
/// top of a Vulkan 1.3 device (dynamic rendering, no render passes, no framebuffer objects).
///
/// The backend keeps the engine's GL conventions:
/// <list type="bullet">
/// <item>framebuffer images store row 0 as the GL bottom row; viewport/scissor map identity and
/// only the final swapchain present flips v;</item>
/// <item>GL winding/face state maps with a flipped front face (framebuffer y inversion);</item>
/// <item>state is accumulated into a pipeline key and reflected into cached pipelines;</item>
/// <item>buffers are uploaded through a per-frame ring arenas; draws read the ring copy of the
/// epoch they were recorded in, or the persistent device-local copy from the upload.</item>
/// </list>
/// Command recording is deferred: GL calls outside <see cref="BeginFrame"/> record into a setup
/// command buffer that is submitted before the next frame, calls inside the frame record into
/// the frame command buffer, and readbacks flush both and wait for the device.
/// </summary>
public sealed unsafe partial class GfxVulkan : Gfx {

    // ------------------------------------------------------------------ device

    readonly IWindow window;
    readonly Vk vk;

    Instance instance;
    KhrSurface khrSurface = null!;
    KhrSwapchain khrSwapchain = null!;
    PhysicalDevice physical;
    Device device;
    Queue queue;
    uint queueFamily;
    SurfaceKHR surface;
    SwapchainKHR swapchain;
    Image[] swapImages = Array.Empty<Image>();
    Format swapFormat = Format.B8G8R8A8Unorm;
    Extent2D swapExtent;
    string deviceName = "?";
    uint apiVersion;
    float minUniformOffsetAlignment = 256f;
    /// <summary>GL clip space is [-1,1] in z; the extension below restores it on pipelines.</summary>
    bool depthClipControlEnabled;

    CommandPool framePool, setupPool;
    CommandBuffer frameCmd, setupCmd;
    Fence frameFence;
    Semaphore imageAvailable, renderFinished;

    bool frameOpen, setupOpen;
    bool inFrame;
    bool imageWaitPending;
    bool renderingActive;
    bool swapDirty;
    uint imageIndex;
    ulong frameIndex;

    readonly List<Action> deferred = new();

    // ------------------------------------------------------------------ state

    uint currentUnit;
    readonly uint[] unitTextures = new uint[32];
    static readonly int[] familyMember = { 0, 1, 2, 3 }; // per texture family index below
    readonly uint[] familyBindings = new uint[4]; // 0=2D, 1=cube, 2=cube array
    const int Family2D = 0, FamilyCube = 1, FamilyCubeArray = 2;

    uint currentFbo, readFbo;
    readonly Dictionary<uint, FboState> fbos = new();
    FboState fbo0 = null!;

    bool blend;
    BlendingFactor blendSrc = BlendingFactor.One, blendDst = BlendingFactor.Zero;
    bool cull = false;
    TriangleFace cullFace = TriangleFace.Back;
    FrontFaceDirection frontFace = FrontFaceDirection.CW;
    bool depthTest = false;
    DepthFunction depthFunc = DepthFunction.Less;
    bool depthMask = true;
    readonly bool[] colorMask = { true, true, true, true };
    bool scissor;
    int vpX, vpY;
    uint vpW, vpH;
    int scX, scY;
    uint scW, scH;
    TriangleFace polygonFace;
    uint polygonMode; // GLEnum.Fill / Line
    float polygonFactor, polygonUnits;
    bool polygonOffset;
    bool depthClamp;
    float clearR, clearG, clearB, clearA = 1f;

    readonly Dictionary<int, (int slot, bool masked, float[] value)> pendingColor = new();
    (bool set, float depth)? pendingDepth;
    float[] clearColorValue = { 0, 0, 0, 1 };

    // ------------------------------------------------------------- resources

    readonly Dictionary<uint, Tex> textures = new();
    readonly Dictionary<uint, Renderbuffer> renderbuffers = new();
    uint nextTexture = 1, nextFramebuffer = 1, nextRenderbuffer = 1;
    uint nextBuffer = 1, nextVao = 1, nextShader = 1, nextProgram = 1, nextQuery = 1;

    readonly Dictionary<uint, Buf> buffers = new();
    readonly Dictionary<uint, Vao> vaos = new();
    readonly Dictionary<uint, Prog> programs = new();

    uint boundArrayBuffer, boundElementBuffer;
    uint currentVao;
    uint currentProgram;
    uint boundRenderbuffer;

    Arena uploadArena = null!;
    Arena uniformArena = null!;
    ulong bufferEpoch;

    Tex backbuffer = null!;
    Tex fallbackTexture = null!;

    // Temp readback target
    Image readbackImage;
    DeviceMemory readbackImageMem;
    ImageView readbackView;
    uint readbackW, readbackH;
    Buffer readbackBuffer;
    DeviceMemory readbackBufferMem;
    ulong readbackBufferSize;
    byte* readbackMapped;

    // ---------------------------------------------------------------- nested

    sealed class Tex {
        public uint Id;
        public Image Img;
        public DeviceMemory Mem;
        public Format Fmt;
        public uint W, H;
        public uint Levels = 1;
        public uint Layers = 1;
        public ImageType Type = ImageType.Type2D;
        public bool IsCube, IsCubeArray, IsDepth;
        public uint AllocW, AllocH, AllocLayers, AllocLevels;
        public readonly Dictionary<string, ImageView> Views = new();
        public int PendingWrite; // 0 none, 1 transfer, 2 attachment

        // GL sampler parameters (defaults match GL)
        public uint MinFilter = 0x2703; // GL_LINEAR_MIPMAP_LINEAR
        public uint MagFilter = 0x2601; // GL_LINEAR
        public uint WrapS = 0x2901, WrapT = 0x2901; // GL_REPEAT
        public float MinLod = -1000f, MaxLod = 1000f;
        public uint CompareMode, CompareFunc = 0x0203; // GL_LEQUAL
        public float[] Border = { 0, 0, 0, 0 };
        public Sampler Sampler;
        public string SamplerKey = string.Empty;

        public uint LevelW (int level) => Math.Max(1u, W >> level);
        public uint LevelH (int level) => Math.Max(1u, H >> level);
    }

    sealed class Renderbuffer {
        public uint Id;
        public Image Img;
        public DeviceMemory Mem;
        public Format Fmt;
        public uint W, H;
        public ImageView View;
        public bool IsDepth;
        public int PendingWrite;
    }

    sealed class Att {
        public int Kind; // 0 none, 1 texture, 2 backbuffer, 3 renderbuffer
        public uint Id;  // texture or renderbuffer id
        public int Level;
        public int Layer;
        public int Face = -1;
    }

    sealed class FboState {
        public uint Id;
        public readonly Att[] Colors = new Att[8];
        public Att Depth = new();
        public readonly List<int> DrawSlots = new() { 0 };
        public int ReadSlot;
        public bool ReadNone;
        public bool ExplicitDraw;
        public FboState () { for (int i = 0; i < Colors.Length; i++) Colors[i] = new Att(); }
    }

    sealed class Buf {
        public uint Id;
        public Buffer Base;
        public DeviceMemory BaseMem;
        public ulong Capacity;
        public ulong Size;
        public ulong Epoch;
        public Buffer RingBuffer;
        public ulong RingOffset;
        public ulong RingSize;
        public bool HasRing;
        /// Set when a recorded draw already reads the current ring slot. A later
        /// BufferSubData must then go to a fresh slot instead of rewriting it in place.
        public bool Referenced;
        /// CPU mirror of the buffer contents. GL's BufferSubData only affects draws recorded
        /// after it, but a Vulkan command buffer executes every draw at submit time, so each
        /// later write needs a snapshot it can copy from without reading device-local memory.
        public nint Shadow;
        public ulong ShadowCapacity;
    }

    sealed class VaoAttr {
        public uint Buffer;
        public int Size;
        public VertexAttribPointerType Type;
        public bool Normalized;
        public uint Stride;
        public uint Offset;
        public uint Divisor;
    }

    sealed class Vao {
        public uint Id;
        public readonly Dictionary<uint, VaoAttr> Attributes = new();
        public readonly HashSet<uint> Enabled = new();
        /// GL_ELEMENT_ARRAY_BUFFER binding is per-VAO state; a draw must read the VAO's own
        /// index buffer, not whichever one was bound last.
        public uint ElementBuffer;
    }

    sealed class Arena {
        public Buffer Buffer;
        public DeviceMemory Mem;
        public byte* Mapped;
        public ulong Size;
        public ulong Used;
        public ulong ChunkSize = 4 << 20;

        public (Buffer buffer, ulong offset) Alloc (ulong size, ulong align) {
            ulong start = (Used + align - 1) / align * align;
            if (Buffer.Handle == 0 || start + size > Size) {
                ulong next = Math.Max(ChunkSize, size + align);
                ChunkSize = Math.Min(ChunkSize * 2, 256UL << 20);
                return (default, ulong.MaxValue); // caller grows
            }
            Used = start + size;
            return (Buffer, start);
        }
    }

    /// <summary>One GPU image with cached per-(level,layer,view type) views.</summary>
    sealed class ImageAlloc {
        public Image Img;
        public DeviceMemory Mem;
    }

    // ================================================================ ctor

    public GfxVulkan (IWindow window) {
        this.window = window;
        vk = Vk.GetApi();
        CreateInstance();
        CreateSurface();
        PickPhysicalDevice();
        CreateDevice();
        CreateSwapchain();
        CreateFrameObjects();
        uploadArena = new Arena();
        uniformArena = new Arena();
        fbo0 = new FboState { Id = 0 };
        fbo0.Colors[0].Kind = 2;
        fbo0.DrawSlots.Add(0);
        fbos[0] = fbo0;
        backbuffer = NewInternalTexture("backbuffer");
        fallbackTexture = NewInternalTexture("fallback");
        CreateInternalPipelines();
        Log.log($"[Vulkan] {deviceName} (API {apiVersion >> 22}.{(apiVersion >> 12) & 0x3FF}) — {swapExtent.Width}x{swapExtent.Height} {swapFormat}", LogType.info);
    }

    public override bool IsVulkan => true;
    public override string BackendName => "Vulkan";
    public override int FrameIndex => (int)frameIndex;
    public override GLEnum GetError () => GLEnum.NoError;

    public override void Dispose () {
        try {
            if (device.Handle != 0) {
                vk.DeviceWaitIdle(device);
                foreach (Action a in deferred) a();
                deferred.Clear();
                foreach (Tex t in textures.Values) DestroyTex(t);
                textures.Clear();
                foreach (Renderbuffer r in renderbuffers.Values) DestroyRenderbuffer(r);
                renderbuffers.Clear();
                foreach (Buf b in buffers.Values) DestroyBuf(b);
                buffers.Clear();
                DestroyTex(backbuffer); DestroyTex(fallbackTexture);
                if (readbackView.Handle != 0) vk.DestroyImageView(device, readbackView, null);
                if (readbackImage.Handle != 0) vk.DestroyImage(device, readbackImage, null);
                if (readbackImageMem.Handle != 0) vk.FreeMemory(device, readbackImageMem, null);
                if (readbackBuffer.Handle != 0) vk.DestroyBuffer(device, readbackBuffer, null);
                if (readbackBufferMem.Handle != 0) vk.FreeMemory(device, readbackBufferMem, null);
                DestroyArena(uploadArena); DestroyArena(uniformArena);
                DestroySwapchain();
                vk.DestroySemaphore(device, imageAvailable, null);
                vk.DestroySemaphore(device, renderFinished, null);
                vk.DestroyFence(device, frameFence, null);
                vk.DestroyCommandPool(device, framePool, null);
                vk.DestroyCommandPool(device, setupPool, null);
                vk.DestroyDevice(device, null);
            }
            if (instance.Handle != 0) {
                khrSurface?.DestroySurface(instance, surface, null);
                vk.DestroyInstance(instance, null);
            }
        } catch (Exception ex) {
            Log.log($"[Vulkan] dispose error: {ex.Message}", LogType.warning);
        }
        vk.Dispose();
    }

    // ============================================================ init

    void CreateInstance () {
        ApplicationInfo app = new() {
            SType = StructureType.ApplicationInfo,
            PApplicationName = (byte*)Marshal.StringToCoTaskMemUTF8("Engine"),
            ApplicationVersion = 1,
            PEngineName = (byte*)Marshal.StringToCoTaskMemUTF8("Engine"),
            EngineVersion = 1,
            ApiVersion = Vk.MakeVersion(1, 3, 0),
        };
        try {
            if (!(window is IVkSurfaceSource src))
                throw new Exception("window does not expose a Vulkan surface source");
            IVkSurface vkSurface = src.VkSurface ?? throw new Exception("native Vulkan surface unavailable");
            byte** extensions = vkSurface.GetRequiredExtensions(out uint count);

            InstanceCreateInfo ci = new() {
                SType = StructureType.InstanceCreateInfo,
                PApplicationInfo = &app,
                EnabledExtensionCount = count,
                PpEnabledExtensionNames = extensions,
            };
            Result r = vk.CreateInstance(in ci, null, out instance);
            if (r != Result.Success) throw new Exception($"vkCreateInstance failed: {r}");
            if (!vk.TryGetInstanceExtension(instance, out khrSurface))
                throw new Exception("VK_KHR_surface missing");
            this.vkSurface = vkSurface;
            Log.log($"Vulkan instance extensions: {count}", LogType.info);
        } finally {
            Marshal.FreeCoTaskMem((IntPtr)app.PApplicationName);
            Marshal.FreeCoTaskMem((IntPtr)app.PEngineName);
        }
    }

    IVkSurface vkSurface = null!;

    void CreateSurface () {
        VkNonDispatchableHandle h = vkSurface.Create<byte>(new VkHandle((nint)instance.Handle), null);
        if (h.Handle == 0) throw new Exception("vk surface creation failed");
        surface = new SurfaceKHR(h.Handle);
    }

    void PickPhysicalDevice () {
        PhysicalDevice[] devices = System.Linq.Enumerable.ToArray(vk.GetPhysicalDevices(instance));
        if (devices.Length == 0) throw new Exception("no Vulkan physical devices");
        PhysicalDevice best = default;
        uint bestVersion = 0;
        foreach (PhysicalDevice pd in devices) {
            PhysicalDeviceProperties props;
            vk.GetPhysicalDeviceProperties(pd, &props);
            if (props.ApiVersion < Vk.MakeVersion(1, 3, 0)) continue;
            if (!FindQueueFamily(pd, out _, false)) continue;
            if (props.ApiVersion > bestVersion) { best = pd; bestVersion = props.ApiVersion; }
        }
        if (best.Handle == 0) throw new Exception("no Vulkan 1.3 device with a graphics+present queue");
        physical = best;
        PhysicalDeviceProperties chosen;
        vk.GetPhysicalDeviceProperties(physical, &chosen);
        apiVersion = chosen.ApiVersion;
        try {
            int off = (int)Marshal.OffsetOf<PhysicalDeviceProperties>(nameof(PhysicalDeviceProperties.DeviceName));
            deviceName = Marshal.PtrToStringUTF8((IntPtr)(&chosen) + off) ?? "?";
        } catch { deviceName = "?"; }
        FindQueueFamily(physical, out queueFamily, true);
    }

    bool FindQueueFamily (PhysicalDevice pd, out uint family, bool requirePresent) {
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(pd, ref count, null);
        QueueFamilyProperties[] props = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* p = props) vk.GetPhysicalDeviceQueueFamilyProperties(pd, ref count, p);
        for (uint i = 0; i < count; i++) {
            if ((props[i].QueueFlags & QueueFlags.GraphicsBit) == 0) continue;
            if (requirePresent) {
                Bool32 support = false;
                khrSurface.GetPhysicalDeviceSurfaceSupport(pd, i, surface, out support);
                if (!support) continue;
            }
            family = i;
            return true;
        }
        family = 0;
        return false;
    }

    /// <summary>True when the physical device exposes <paramref name="name"/> as a device extension.</summary>
    bool HasDeviceExtension (string name) {
        uint count = 0;
        vk.EnumerateDeviceExtensionProperties(physical, (string?)null, ref count, null);
        ExtensionProperties[] props = new ExtensionProperties[count];
        fixed (ExtensionProperties* p = props)
            vk.EnumerateDeviceExtensionProperties(physical, (string?)null, ref count, p);
        foreach (ExtensionProperties ep in props)
            if (Marshal.PtrToStringUTF8((IntPtr)ep.ExtensionName) == name) return true;
        return false;
    }

    void CreateDevice () {
        float priority = 1f;
        DeviceQueueCreateInfo qci = new() {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = queueFamily,
            QueueCount = 1,
            PQueuePriorities = &priority,
        };
        bool depthClipExt = HasDeviceExtension("VK_EXT_depth_clip_control");
        PhysicalDeviceDepthClipControlFeaturesEXT depthClip = new() {
            SType = StructureType.PhysicalDeviceDepthClipControlFeaturesExt,
        };
        PhysicalDeviceVulkan13Features features13 = new() {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            DynamicRendering = true,
            Synchronization2 = false,
        };
        if (depthClipExt) features13.PNext = &depthClip;
        PhysicalDeviceFeatures2 features2 = new() {
            SType = StructureType.PhysicalDeviceFeatures2,
            PNext = &features13,
        };
        vk.GetPhysicalDeviceFeatures2(physical, &features2);
        if (!features13.DynamicRendering)
            throw new Exception("device does not support VK_KHR_dynamic_rendering / Vulkan 1.3 core");
        depthClipControlEnabled = depthClipExt && depthClip.DepthClipControl;
        depthClip.DepthClipControl = depthClipControlEnabled;
        Log.log($"[Vulkan] VK_EXT_depth_clip_control present={depthClipExt} enabled={depthClipControlEnabled}", LogType.info);

        PhysicalDeviceFeatures core = default;
        core.FillModeNonSolid = true;

        string[] extensions = depthClipControlEnabled
            ? ["VK_KHR_swapchain", "VK_EXT_depth_clip_control"]
            : ["VK_KHR_swapchain"];
        byte*[] names = new byte*[extensions.Length];
        for (int i = 0; i < extensions.Length; i++) {
            byte[] e = Encoding.UTF8.GetBytes(extensions[i]);
            byte* p = stackalloc byte[e.Length + 1];
            e.CopyTo(new Span<byte>(p, e.Length));
            p[e.Length] = 0;
            names[i] = p;
        }
        fixed (byte** ppExt = names) {
            DeviceCreateInfo ci = new() {
                SType = StructureType.DeviceCreateInfo,
                PNext = depthClipControlEnabled ? &depthClip : null,
                QueueCreateInfoCount = 1,
                PQueueCreateInfos = &qci,
                PEnabledFeatures = &core,
                EnabledExtensionCount = (uint)names.Length,
                PpEnabledExtensionNames = ppExt,
            };
            Result r = vk.CreateDevice(physical, in ci, null, out device);
            if (r != Result.Success) throw new Exception($"vkCreateDevice failed: {r}");
        }
        if (!vk.TryGetDeviceExtension(instance, device, out khrSwapchain))
            throw new Exception("VK_KHR_swapchain missing");
        vk.GetDeviceQueue(device, queueFamily, 0, out queue);

        PhysicalDeviceProperties props;
        vk.GetPhysicalDeviceProperties(physical, &props);
        minUniformOffsetAlignment = Math.Max(256f, props.Limits.MinUniformBufferOffsetAlignment);
    }

    void CreateFrameObjects () {
        CommandPoolCreateInfo poolInfo = new() {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = queueFamily,
        };
        vk.CreateCommandPool(device, in poolInfo, null, out framePool);
        vk.CreateCommandPool(device, in poolInfo, null, out setupPool);

        CommandBufferAllocateInfo alloc = new() {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = framePool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        vk.AllocateCommandBuffers(device, in alloc, out frameCmd);
        alloc.CommandPool = setupPool;
        vk.AllocateCommandBuffers(device, in alloc, out setupCmd);

        FenceCreateInfo fenceInfo = new() { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        vk.CreateFence(device, in fenceInfo, null, out frameFence);
        SemaphoreCreateInfo semInfo = new() { SType = StructureType.SemaphoreCreateInfo };
        vk.CreateSemaphore(device, in semInfo, null, out imageAvailable);
        vk.CreateSemaphore(device, in semInfo, null, out renderFinished);

        CreateDescriptorPools();
    }

    void CreateSwapchain () {
        SurfaceCapabilitiesKHR caps;
        khrSurface.GetPhysicalDeviceSurfaceCapabilities(physical, surface, &caps);

        uint formatCount = 0;
        khrSurface.GetPhysicalDeviceSurfaceFormats(physical, surface, ref formatCount, null);
        SurfaceFormatKHR[] formats = new SurfaceFormatKHR[formatCount];
        fixed (SurfaceFormatKHR* p = formats) khrSurface.GetPhysicalDeviceSurfaceFormats(physical, surface, ref formatCount, p);
        SurfaceFormatKHR chosen = formats[0];
        foreach (SurfaceFormatKHR f in formats) {
            if ((f.Format == Format.B8G8R8A8Unorm || f.Format == Format.R8G8B8A8Unorm)
                && f.ColorSpace == ColorSpaceKHR.ColorSpaceSrgbNonlinearKhr) { chosen = f; break; }
        }

        Extent2D extent = caps.CurrentExtent;
        if (extent.Width == uint.MaxValue) {
            Vector2D<int> size = window.FramebufferSize;
            extent.Width = (uint)Math.Clamp(size.X, (int)caps.MinImageExtent.Width, (int)caps.MaxImageExtent.Width);
            extent.Height = (uint)Math.Clamp(size.Y, (int)caps.MinImageExtent.Height, (int)caps.MaxImageExtent.Height);
        }
        if (extent.Width == 0 || extent.Height == 0) { extent.Width = 1; extent.Height = 1; }

        uint imageCount = Math.Max(caps.MinImageCount + 1, 2u);
        if (0 < caps.MaxImageCount && caps.MaxImageCount < imageCount) imageCount = caps.MaxImageCount;

        CompositeAlphaFlagsKHR alpha = CompositeAlphaFlagsKHR.OpaqueBitKhr;
        if ((caps.SupportedCompositeAlpha & CompositeAlphaFlagsKHR.PreMultipliedBitKhr) != 0)
            alpha = CompositeAlphaFlagsKHR.PreMultipliedBitKhr;

        SwapchainKHR old = swapchain;
        SwapchainCreateInfoKHR ci = new() {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = surface,
            MinImageCount = imageCount,
            ImageFormat = chosen.Format,
            ImageColorSpace = chosen.ColorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = ImageUsageFlags.TransferDstBit,
            ImageSharingMode = SharingMode.Exclusive,
            PreTransform = caps.CurrentTransform,
            CompositeAlpha = alpha,
            PresentMode = PresentModeKHR.FifoKhr,
            Clipped = true,
            OldSwapchain = old,
        };
        Result r = khrSwapchain.CreateSwapchain(device, in ci, null, out swapchain);
        if (r != Result.Success) throw new Exception($"vkCreateSwapchainKHR failed: {r}");
        if (old.Handle != 0) khrSwapchain.DestroySwapchain(device, old, null);

        swapFormat = chosen.Format;
        swapExtent = extent;
        swapDirty = false;

        uint count = 0;
        khrSwapchain.GetSwapchainImages(device, swapchain, ref count, null);
        swapImages = new Image[count];
        fixed (Image* p = swapImages) khrSwapchain.GetSwapchainImages(device, swapchain, ref count, p);

        EnsureBackbuffer(extent.Width, extent.Height);
    }

    void DestroySwapchain () {
        if (swapchain.Handle != 0) {
            khrSwapchain.DestroySwapchain(device, swapchain, null);
            swapchain = default;
        }
        swapImages = Array.Empty<Image>();
    }

    void RecreateSwapchain () {
        vk.DeviceWaitIdle(device);
        DestroySwapchain();
        CreateSwapchain();
    }

    // ============================================================ frame

    public override void BeginFrame () {
        if (inFrame) return;
        FlushSetup();
        Fence waitFence = frameFence;
        vk.WaitForFences(device, 1, &waitFence, true, ulong.MaxValue);

        RunDeferred();
        ResetArena(uploadArena);
        ResetArena(uniformArena);
        ClearDescriptorCaches();
        bufferEpoch++;

        if (swapDirty || WindowResized()) RecreateSwapchain();
        EnsureBackbuffer(swapExtent.Width, swapExtent.Height);

        Result acquire = khrSwapchain.AcquireNextImage(device, swapchain, ulong.MaxValue, imageAvailable, default, ref imageIndex);
        if (acquire == Result.ErrorOutOfDateKhr || acquire == Result.SuboptimalKhr) {
            RecreateSwapchain();
            acquire = khrSwapchain.AcquireNextImage(device, swapchain, ulong.MaxValue, imageAvailable, default, ref imageIndex);
        }
        if (acquire != Result.Success && acquire != Result.SuboptimalKhr)
            throw new Exception($"vkAcquireNextImageKHR failed: {acquire}");

        vk.ResetCommandPool(device, framePool, CommandPoolResetFlags.None);
        BeginCmd(frameCmd);
        frameOpen = true;
        inFrame = true;
        imageWaitPending = true;
        renderingActive = false;
        currentFbo = 0;
        readFbo = 0;
        currentVao = 0;
        currentProgram = 0;
    }

    bool WindowResized () {
        Vector2D<int> size = window.FramebufferSize;
        if (size.X <= 0 || size.Y <= 0) return false;
        return (uint)size.X != swapExtent.Width || (uint)size.Y != swapExtent.Height;
    }

    public override void EndFrame () {
        if (!inFrame) return;
        ConsumePendingClears();
        EndRenderingQuiet();
        PresentToSwapchain();
        vk.EndCommandBuffer(frameCmd);
        frameOpen = false;

        Submit(frameCmd, true, true, frameFence);
        imageWaitPending = false;

        SwapchainKHR sc = swapchain;
        uint idx = imageIndex;
        Semaphore presentSem = renderFinished;
        PresentInfoKHR pi = new() {
            SType = StructureType.PresentInfoKhr,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &presentSem,
            SwapchainCount = 1,
            PSwapchains = &sc,
            PImageIndices = &idx,
        };
        Result r = khrSwapchain.QueuePresent(queue, in pi);
        if (r == Result.ErrorOutOfDateKhr || r == Result.SuboptimalKhr) swapDirty = true;
        else if (r != Result.Success) Log.log($"[Vulkan] present failed: {r}", LogType.warning);

        inFrame = false;
        renderingActive = false;
        frameIndex++;
    }

    public override void Flush () => FlushSetup();

    void RunDeferred () {
        if (deferred.Count == 0) return;
        foreach (Action a in deferred) a();
        deferred.Clear();
        ClearDescriptorCaches();
    }

    void Submit (CommandBuffer cmd, bool waitImage, bool signalPresent, Fence fence) {
        Semaphore waitSem = imageAvailable;
        Semaphore signalSem = renderFinished;
        PipelineStageFlags waitStage = PipelineStageFlags.ColorAttachmentOutputBit;
        SubmitInfo si = new() {
            SType = StructureType.SubmitInfo,
            WaitSemaphoreCount = (uint)(waitImage ? 1 : 0),
            PWaitSemaphores = &waitSem,
            PWaitDstStageMask = &waitStage,
            SignalSemaphoreCount = (uint)(signalPresent ? 1 : 0),
            PSignalSemaphores = &signalSem,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
        };
        if (fence.Handle != 0) vk.ResetFences(device, 1, &fence);
        Result r = vk.QueueSubmit(queue, 1, in si, fence);
        if (r != Result.Success) Log.log($"[Vulkan] queue submit failed: {r}", LogType.warning);
    }

    void BeginCmd (CommandBuffer cb) {
        CommandBufferBeginInfo bi = new() { SType = StructureType.CommandBufferBeginInfo };
        vk.BeginCommandBuffer(cb, in bi);
    }

    /// <summary>Command buffer new allocations record into.</summary>
    CommandBuffer CB => frameOpen ? frameCmd : SetupCB();

    CommandBuffer SetupCB () {
        if (!setupOpen) {
            vk.ResetCommandPool(device, setupPool, CommandPoolResetFlags.None);
            BeginCmd(setupCmd);
            setupOpen = true;
        }
        return setupCmd;
    }

    void FlushSetup () {
        if (!setupOpen) return;
        vk.EndCommandBuffer(setupCmd);
        setupOpen = false;
        Submit(setupCmd, false, false, default);
        vk.QueueWaitIdle(queue);
        RunDeferred();
        ResetArena(uniformArena);
        ClearDescriptorCaches();
        bufferEpoch++;
    }

    // ============================================================ swapchain present

    void PresentToSwapchain () {
        if (swapImages.Length == 0) return;
        Image dst = swapImages[imageIndex];
        Extent2D dstExtent = swapExtent;

        BarrierImage(dst, ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
            PipelineStageFlags.TopOfPipeBit, 0, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit,
            ImageAspectFlags.ColorBit, 0, 1, 0, 1);

        SampleBarrier(backbuffer);

        BarrierTex(backbuffer, ImageLayout.General, ImageLayout.TransferSrcOptimal,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.ShaderReadBit,
            PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit);

        ImageBlit region = new() {
            SrcSubresource = new ImageSubresourceLayers {
                AspectMask = ImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            DstSubresource = new ImageSubresourceLayers {
                AspectMask = ImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            SrcOffsets = new ImageBlit.SrcOffsetsBuffer {
                Element0 = new Offset3D(0, (int)backbuffer.H, 0),
                Element1 = new Offset3D((int)backbuffer.W, 0, 1),
            },
            DstOffsets = new ImageBlit.DstOffsetsBuffer {
                Element0 = new Offset3D(0, 0, 0),
                Element1 = new Offset3D((int)dstExtent.Width, (int)dstExtent.Height, 1),
            },
        };
        vk.CmdBlitImage(frameCmd, backbuffer.Img, ImageLayout.TransferSrcOptimal,
            dst, ImageLayout.TransferDstOptimal, 1, &region, Filter.Linear);

        BarrierImage(dst, ImageLayout.TransferDstOptimal, ImageLayout.PresentSrcKhr,
            PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit,
            PipelineStageFlags.BottomOfPipeBit, 0,
            ImageAspectFlags.ColorBit, 0, 1, 0, 1);

        BarrierTex(backbuffer, ImageLayout.TransferSrcOptimal, ImageLayout.General,
            PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit,
            PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.ShaderReadBit | AccessFlags.ColorAttachmentWriteBit);
    }

    // ============================================================ arenas

    (Buffer buffer, ulong offset) ArenaAlloc (Arena arena, ulong size, ulong align, string kind) {
        ulong start = (arena.Used + align - 1) / align * align;
        if (arena.Buffer.Handle == 0 || start + size > arena.Size) {
            ulong next = Math.Max(arena.ChunkSize, size + align);
            ulong chunk = Math.Min(arena.ChunkSize * 2, 256UL << 20);
            CreateArenaBuffer(arena, next);
            start = 0;
        }
        arena.Used = start + size;
        return (arena.Buffer, start);
    }

    void CreateArenaBuffer (Arena arena, ulong size) {
        if (arena.Buffer.Handle != 0) {
            Buffer old = arena.Buffer;
            DeviceMemory oldMem = arena.Mem;
            deferred.Add(() => { vk.DestroyBuffer(device, old, null); vk.FreeMemory(device, oldMem, null); });
        }
        BufferUsageFlags usage = BufferUsageFlags.VertexBufferBit | BufferUsageFlags.IndexBufferBit
            | BufferUsageFlags.UniformBufferBit | BufferUsageFlags.StorageBufferBit
            | BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit;
        CreateHostBuffer(size, usage, out arena.Buffer, out arena.Mem, out arena.Mapped);
        arena.Size = size;
        arena.Used = 0;
    }

    void ResetArena (Arena arena) => arena.Used = 0;

    void DestroyArena (Arena arena) {
        if (arena.Buffer.Handle == 0) return;
        vk.UnmapMemory(device, arena.Mem);
        vk.DestroyBuffer(device, arena.Buffer, null);
        vk.FreeMemory(device, arena.Mem, null);
    }

    // ============================================================ buffers

    static BufferUsageFlags MapUsage () => BufferUsageFlags.VertexBufferBit | BufferUsageFlags.IndexBufferBit
        | BufferUsageFlags.UniformBufferBit | BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit;

    public override uint GenBuffer () {
        uint id = nextBuffer++;
        buffers[id] = new Buf { Id = id };
        return id;
    }

    public override void DeleteBuffer (uint buffer) {
        if (!buffers.TryGetValue(buffer, out Buf? b)) return;
        buffers.Remove(buffer);
        if (b.HasRing) { b.HasRing = false; }
        if (b.Shadow != 0) { NativeMemory.Free((void*)b.Shadow); b.Shadow = 0; b.ShadowCapacity = 0; }
        if (b.Base.Handle != 0) {
            Buffer baseBuf = b.Base; DeviceMemory mem = b.BaseMem;
            deferred.Add(() => { vk.DestroyBuffer(device, baseBuf, null); vk.FreeMemory(device, mem, null); });
        }
    }

    public override void BindBuffer (GLEnum target, uint buffer) => BindBufferCore(target, buffer);
    public override void BindBuffer (BufferTargetARB target, uint buffer) => BindBufferCore((GLEnum)target, buffer);

    void BindBufferCore (GLEnum target, uint buffer) {
        if (target == GLEnum.ArrayBuffer) boundArrayBuffer = buffer;
        else if (target == GLEnum.ElementArrayBuffer) {
            boundElementBuffer = buffer;
            CurrentVao().ElementBuffer = buffer;
        }
    }

    public override unsafe void BufferData (GLEnum target, nuint size, void* data, GLEnum usage) => BufferDataCore(target, size, data);
    public override unsafe void BufferData (BufferTargetARB target, nuint size, void* data, BufferUsageARB usage) => BufferDataCore((GLEnum)target, size, data);

    /// <summary>Grows the CPU mirror so it holds at least the buffer's current size.</summary>
    void EnsureShadow (Buf b) {
        if (b.Shadow != 0 && b.ShadowCapacity >= b.Size) return;
        ulong capacity = Math.Max(b.Size, 256);
        if (b.Shadow != 0) NativeMemory.Free((void*)b.Shadow);
        b.Shadow = (nint)NativeMemory.Alloc((nuint)capacity);
        NativeMemory.Clear((void*)b.Shadow, (nuint)capacity);
        b.ShadowCapacity = capacity;
    }

    unsafe void BufferDataCore (GLEnum target, nuint size, void* data) {
        uint id = TargetBuffer(target);
        if (id == 0) return;
        Buf b = buffers[id];
        b.Size = (ulong)size;

        if (b.Base.Handle == 0 || b.Capacity < (ulong)size) {
            if (b.Base.Handle != 0) {
                Buffer old = b.Base; DeviceMemory oldMem = b.BaseMem;
                deferred.Add(() => { vk.DestroyBuffer(device, old, null); vk.FreeMemory(device, oldMem, null); });
            }
            (b.Base, b.BaseMem) = CreateDeviceBuffer((ulong)size, MapUsage() | BufferUsageFlags.TransferSrcBit);
            b.Capacity = (ulong)size;
            b.Epoch = 0;
        }

        if (size == 0) return;

        EnsureShadow(b);
        if (data is not null) {
            System.Buffer.MemoryCopy(data, (void*)b.Shadow, (long)size, (long)size);
        } else {
            NativeMemory.Clear((void*)b.Shadow, size);
        }

        (Buffer ringBuf, ulong ringOff) = ArenaAlloc(uploadArena, (ulong)size, 16, "buffer");
        b.RingBuffer = ringBuf;
        b.RingOffset = ringOff;
        b.RingSize = (ulong)size;
        b.Epoch = bufferEpoch;
        b.HasRing = true;
        b.Referenced = false;

        System.Buffer.MemoryCopy((void*)b.Shadow, uploadArena.Mapped + ringOff, (long)size, (long)size);

        BufferCopy copy = new() { SrcOffset = ringOff, DstOffset = 0, Size = (ulong)size };
        vk.CmdCopyBuffer(CB, ringBuf, b.Base, 1, &copy);
    }

    public override unsafe void BufferSubData (GLEnum target, nint offset, nuint size, void* data) => BufferSubDataCore(target, offset, size, data);
    public override unsafe void BufferSubData (BufferTargetARB target, nint offset, nuint size, void* data) => BufferSubDataCore((GLEnum)target, offset, size, data);

    unsafe void BufferSubDataCore (GLEnum target, nint offset, nuint size, void* data) {
        uint id = TargetBuffer(target);
        if (id == 0 || size == 0 || data is null) return;
        Buf b = buffers[id];
        if (b.Size == 0) return;
        ulong off = (ulong)offset;
        if (off + (ulong)size > b.Size) return;

        EnsureShadow(b);
        System.Buffer.MemoryCopy(data, (byte*)b.Shadow + off, (long)size, (long)size);

        /// A draw already recorded this epoch reads the current ring slot at submit time, so a
        /// write must go to a fresh snapshot instead of rewriting that slot in place.
        if (!b.HasRing || b.Epoch != bufferEpoch || b.Referenced) {
            (Buffer ringBuf, ulong ringOff) = ArenaAlloc(uploadArena, b.Size, 16, "buffer");
            b.RingBuffer = ringBuf;
            b.RingOffset = ringOff;
            b.RingSize = b.Size;
            b.Epoch = bufferEpoch;
            b.HasRing = true;
            b.Referenced = false;
            System.Buffer.MemoryCopy((void*)b.Shadow, uploadArena.Mapped + ringOff, (long)b.Size, (long)b.Size);
        } else {
            System.Buffer.MemoryCopy(data, uploadArena.Mapped + b.RingOffset + off, (long)size, (long)size);
        }

        /// Keep the persistent copy current for frames that draw the buffer without rewriting it.
        BufferCopy baseCopy = new() { SrcOffset = b.RingOffset + off, DstOffset = off, Size = (ulong)size };
        vk.CmdCopyBuffer(CB, b.RingBuffer, b.Base, 1, &baseCopy);
    }

    /// GL binds vertex and index buffers independently: BufferData targets the buffer bound to
    /// the passed target, not whichever buffer happens to be bound at all.
    uint TargetBuffer (GLEnum target) =>
        target == GLEnum.ElementArrayBuffer ? CurrentVao().ElementBuffer : boundArrayBuffer;

    (Buffer buffer, ulong offset) DrawBufferRange (Buf b) {
        if (b.HasRing && b.Epoch == bufferEpoch) {
            b.Referenced = true;
            return (b.RingBuffer, b.RingOffset);
        }
        return (b.Base, 0);
    }

    // ============================================================ VAO

    public override uint GenVertexArray () {
        uint id = nextVao++;
        vaos[id] = new Vao { Id = id };
        return id;
    }

    public override void DeleteVertexArray (uint array) => vaos.Remove(array);
    public override void BindVertexArray (uint array) => currentVao = array;

    Vao CurrentVao () {
        if (currentVao == 0 || !vaos.TryGetValue(currentVao, out Vao? v)) {
            v = new Vao { Id = 0 };
            vaos[0] = v;
        }
        return v;
    }

    public override void EnableVertexAttribArray (uint index) => CurrentVao().Enabled.Add(index);

    public override void VertexAttribPointer (uint index, int size, VertexAttribPointerType type, bool normalized, uint stride, void* pointer) {
        Vao v = CurrentVao();
        v.Attributes[index] = new VaoAttr {
            Buffer = boundArrayBuffer,
            Size = size,
            Type = type,
            Normalized = normalized,
            Stride = stride,
            Offset = (uint)(nuint)pointer,
            Divisor = v.Attributes.TryGetValue(index, out VaoAttr? prev) ? prev.Divisor : 0,
        };
    }

    public override void VertexAttribDivisor (uint index, uint divisor) {
        Vao v = CurrentVao();
        if (!v.Attributes.TryGetValue(index, out VaoAttr? a)) {
            a = new VaoAttr();
            v.Attributes[index] = a;
        }
        a.Divisor = divisor;
    }

    static (Format format, uint size) AttribFormat (int size, VertexAttribPointerType type, bool normalized) => type switch {
        VertexAttribPointerType.Float => size switch {
            1 => (Format.R32Sfloat, 4),
            2 => (Format.R32G32Sfloat, 8),
            3 => (Format.R32G32B32Sfloat, 12),
            _ => (Format.R32G32B32A32Sfloat, 16),
        },
        VertexAttribPointerType.HalfFloat => size switch {
            2 => (Format.R16G16Sfloat, 4),
            3 => (Format.R16G16B16Sfloat, 6),
            _ => (Format.R16G16B16A16Sfloat, 8),
        },
        VertexAttribPointerType.UnsignedByte => size switch {
            2 => (normalized ? Format.R8G8Unorm : Format.R8G8Uint, 2),
            3 => (normalized ? Format.R8G8B8Unorm : Format.R8G8B8Uint, 3),
            _ => (normalized ? Format.R8G8B8A8Unorm : Format.R8G8B8A8Uint, 4),
        },
        VertexAttribPointerType.Byte => size switch {
            2 => (normalized ? Format.R8G8SNorm : Format.R8G8Sint, 2),
            3 => (normalized ? Format.R8G8B8SNorm : Format.R8G8B8Sint, 3),
            _ => (normalized ? Format.R8G8B8A8SNorm : Format.R8G8B8A8Sint, 4),
        },
        VertexAttribPointerType.UnsignedShort => size switch {
            2 => (normalized ? Format.R16G16Unorm : Format.R16G16Uint, 4),
            4 => (normalized ? Format.R16G16B16A16Unorm : Format.R16G16B16A16Uint, 8),
            _ => (normalized ? Format.R16Unorm : Format.R16Uint, 2),
        },
        VertexAttribPointerType.UnsignedInt => size switch {
            2 => (Format.R32G32Uint, 8),
            3 => (Format.R32G32B32Uint, 12),
            4 => (Format.R32G32B32A32Uint, 16),
            _ => (Format.R32Uint, 4),
        },
        VertexAttribPointerType.Int => size switch {
            2 => (Format.R32G32Sint, 8),
            3 => (Format.R32G32B32Sint, 12),
            4 => (Format.R32G32B32A32Sint, 16),
            _ => (Format.R32Sint, 4),
        },
        _ => (Format.R32G32B32A32Sfloat, 16),
    };

    // ============================================================ draw

    static PrimitiveTopology MapTopology (PrimitiveType mode) => mode switch {
        PrimitiveType.Points => PrimitiveTopology.PointList,
        PrimitiveType.Lines => PrimitiveTopology.LineList,
        PrimitiveType.LineLoop => PrimitiveTopology.LineStrip,
        PrimitiveType.LineStrip => PrimitiveTopology.LineStrip,
        PrimitiveType.TriangleStrip => PrimitiveTopology.TriangleStrip,
        PrimitiveType.TriangleFan => PrimitiveTopology.TriangleFan,
        _ => PrimitiveTopology.TriangleList,
    };

    public override void DrawArrays (PrimitiveType mode, int first, uint count) {
        Prog? p = CurrentProg();
        if (p is null || count == 0) return;
        Draw(p, MapTopology(mode), count, 0, false, first, 1);
    }

    public override void DrawElements (PrimitiveType mode, uint count, DrawElementsType type, void* indices) {
        Prog? p = CurrentProg();
        if (p is null || count == 0) return;
        Draw(p, MapTopology(mode), count, (ulong)(nuint)indices, true, 0, 1);
    }

    public override void DrawElementsInstanced (PrimitiveType mode, uint count, DrawElementsType type, void* indices, uint instancecount) {
        Prog? p = CurrentProg();
        if (p is null || count == 0 || instancecount == 0) return;
        Draw(p, MapTopology(mode), count, (ulong)(nuint)indices, true, 0, instancecount);
    }

    Prog? CurrentProg () => programs.TryGetValue(currentProgram, out Prog? p) ? p : null;

    void Draw (Prog p, PrimitiveTopology topology, uint count, ulong indexOffset, bool indexed, int first, uint instances) {
        if (p.Linked != 1) return;
        EnsureRendering();
        Vao vao = CurrentVao();

        Pipeline pipeline = GetGraphicsPipeline(p, topology, vao);
        CommandBuffer cb = CB;
        vk.CmdBindPipeline(cb, PipelineBindPoint.Graphics, pipeline);

        // perpendicular dynamic state
        Viewport vp = new(vpX, vpY, vpW, vpH, 0, 1);
        vk.CmdSetViewport(cb, 0, 1, &vp);
        Rect2D sc;
        if (scissor) sc = new Rect2D { Offset = new Offset2D(scX, scY), Extent = new Extent2D(scW, scH) };
        else sc = new Rect2D { Offset = new Offset2D(0, 0), Extent = activeExtent };
        vk.CmdSetScissor(cb, 0, 1, &sc);
        if (polygonOffset) {
            // GL factor -> slope, GL units -> constant
            vk.CmdSetDepthBias(cb, polygonFactor, 0f, polygonUnits);
        }

        BindDescriptors(p, cb);

        // vertex buffers
        foreach (var kv in SortedAttribs(vao)) {
            uint loc = kv.Key;
            VaoAttr a = kv.Value;
            if (!vao.Enabled.Contains(loc) || a.Buffer == 0) continue;
            if (!buffers.TryGetValue(a.Buffer, out Buf? b)) continue;
            (Buffer vb, ulong baseOffset) = DrawBufferRange(b);
            ulong offset = baseOffset + a.Offset;
            vk.CmdBindVertexBuffers(cb, loc, 1, &vb, &offset);
        }

        if (indexed) {
            Buf? ib = vao.ElementBuffer != 0 && buffers.TryGetValue(vao.ElementBuffer, out Buf? b2) ? b2 : null;
            if (ib is null) return;
            (Buffer eb, ulong ebase) = DrawBufferRange(ib);
            vk.CmdBindIndexBuffer(cb, eb, ebase + indexOffset, IndexType.Uint32);
            vk.CmdDrawIndexed(cb, count, instances, 0, 0, 0);
        } else {
            vk.CmdDraw(cb, count, instances, (uint)first, 0);
        }
    }

    IEnumerable<KeyValuePair<uint, VaoAttr>> SortedAttribs (Vao vao) {
        List<uint> keys = new(vao.Attributes.Keys);
        keys.Sort();
        foreach (uint k in keys) yield return new KeyValuePair<uint, VaoAttr>(k, vao.Attributes[k]);
    }

    // ============================================================ state

    public override void Enable (EnableCap cap) => SetCap(cap, true);
    public override void Disable (EnableCap cap) => SetCap(cap, false);

    void SetCap (EnableCap cap, bool on) {
        switch (cap) {
        case EnableCap.Blend: blend = on; break;
        case EnableCap.CullFace: cull = on; break;
        case EnableCap.DepthTest: depthTest = on; break;
        case EnableCap.ScissorTest: scissor = on; break;
        case EnableCap.DepthClamp: depthClamp = on; break;
        case EnableCap.PolygonOffsetFill: polygonOffset = on; break;
        default: break;
        }
    }

    public override bool IsEnabled (EnableCap cap) => cap switch {
        EnableCap.Blend => blend,
        EnableCap.CullFace => cull,
        EnableCap.DepthTest => depthTest,
        EnableCap.ScissorTest => scissor,
        EnableCap.DepthClamp => depthClamp,
        EnableCap.PolygonOffsetFill => polygonOffset,
        _ => false,
    };

    public override void BlendFunc (BlendingFactor sfactor, BlendingFactor dfactor) { blendSrc = sfactor; blendDst = dfactor; }
    public override void CullFace (TriangleFace mode) => cullFace = mode;
    public override void FrontFace (FrontFaceDirection mode) => frontFace = mode;
    public override void DepthFunc (DepthFunction func) => depthFunc = func;
    public override void DepthMask (bool flag) => depthMask = flag;

    public override void ColorMask (bool red, bool green, bool blue, bool alpha) {
        colorMask[0] = red; colorMask[1] = green; colorMask[2] = blue; colorMask[3] = alpha;
    }

    public override void DepthRange (double near, double far) { }

    public override void Viewport (int x, int y, uint width, uint height) {
        vpX = x; vpY = y; vpW = width; vpH = height;
        if (width > 0 && height > 0) activeExtent = new Extent2D(width, height); // only used before first attachment switch
    }

    public override void Scissor (int x, int y, uint width, uint height) {
        scX = x; scY = y; scW = width; scH = height;
    }

    public override void PolygonMode (TriangleFace face, GLEnum mode) { polygonFace = face; polygonMode = (uint)mode; }
    public override void PolygonOffset (float factor, float units) { polygonFactor = factor; polygonUnits = units; }

    // ============================================================ clears

    public override void ClearColor (float red, float green, float blue, float alpha) {
        clearR = red; clearG = green; clearB = blue; clearA = alpha;
        clearColorValue = new[] { red, green, blue, alpha };
    }

    public override void Clear (ClearBufferMask mask) {
        if ((mask & ClearBufferMask.ColorBufferBit) != 0) {
            foreach (int slot in CurrentDrawSlots())
                AddPendingColor(slot, clearColorValue, !(colorMask[0] && colorMask[1] && colorMask[2] && colorMask[3]));
        }
        if ((mask & ClearBufferMask.DepthBufferBit) != 0)
            pendingDepth = (true, 1f);
    }

    public override void ClearBuffer (GLEnum buffer, int drawbuffer, float[] value) {
        if (buffer == GLEnum.Color)
            AddPendingColor(drawbuffer, value, false);
        else if (buffer == GLEnum.Depth)
            pendingDepth = (true, value.Length > 0 ? value[0] : 1f);
        else if (buffer == GLEnum.Stencil)
            { }
        else if (buffer == GLEnum.DepthStencil) {
            pendingDepth = (true, value.Length > 0 ? value[0] : 1f);
        }
    }

    void AddPendingColor (int slot, float[] value, bool masked) {
        pendingColor[slot] = (slot, masked, new[] { value[0], value[1], value[2], value[3] });
    }

    IEnumerable<int> CurrentDrawSlots () {
        FboState? f = DrawFbo();
        if (f is null) yield break;
        foreach (int s in f.DrawSlots) yield return s;
    }

    // ============================================================ textures

    public override uint GenTexture () {
        uint id = nextTexture++;
        textures[id] = new Tex { Id = id };
        return id;
    }

    public override void DeleteTexture (uint texture) {
        if (!textures.TryGetValue(texture, out Tex? t)) return;
        textures.Remove(texture);
        for (int i = 0; i < unitTextures.Length; i++) if (unitTextures[i] == texture) unitTextures[i] = 0;
        for (int f = 0; f < familyBindings.Length; f++) if (familyBindings[f] == texture) familyBindings[f] = 0;
        deferred.Add(() => DestroyTex(t));
    }

    public override void BindTexture (TextureTarget target, uint texture) {
        int family = FamilyOf(target);
        familyBindings[family] = texture;
        if (currentUnit < unitTextures.Length) unitTextures[currentUnit] = texture;
    }

    public override void ActiveTexture (TextureUnit texture) {
        int unit = (int)texture - (int)TextureUnit.Texture0;
        currentUnit = (uint)Math.Max(0, Math.Min(unit, unitTextures.Length - 1));
    }

    static int FamilyOf (TextureTarget t) {
        if (t == TextureTarget.TextureCubeMapArray) return FamilyCubeArray;
        if (t >= TextureTarget.TextureCubeMapPositiveX && t <= TextureTarget.TextureCubeMapNegativeZ) return FamilyCube;
        if (t == TextureTarget.TextureCubeMap) return FamilyCube;
        return Family2D;
    }

    static bool IsCubeFace (TextureTarget t) => t >= TextureTarget.TextureCubeMapPositiveX && t <= TextureTarget.TextureCubeMapNegativeZ;

    Tex? BoundTex (TextureTarget target) {
        int family = FamilyOf(target);
        return familyBindings[family] != 0 && textures.TryGetValue(familyBindings[family], out Tex? t) ? t : null;
    }

    static Format MapFormat (InternalFormat f) => f switch {
        InternalFormat.Srgb8Alpha8 => Format.R8G8B8A8Srgb,
        InternalFormat.Rgba16f => Format.R16G16B16A16Sfloat,
        InternalFormat.Rgba32f => Format.R32G32B32A32Sfloat,
        InternalFormat.Rgb16f => Format.R16G16B16A16Sfloat,
        InternalFormat.Rgb32f => Format.R32G32B32A32Sfloat,
        InternalFormat.Rgb8 or InternalFormat.Rgb => Format.R8G8B8A8Unorm,
        InternalFormat.R8 => Format.R8Unorm,
        InternalFormat.R32f => Format.R32Sfloat,
        InternalFormat.DepthComponent24 or InternalFormat.DepthComponent24Arb or InternalFormat.DepthComponent32f => Format.D32Sfloat,
        InternalFormat.Depth24Stencil8 => Format.D24UnormS8Uint,
        _ => Format.R8G8B8A8Unorm,
    };

    static bool IsDepthFormat (Format f) => f == Format.D32Sfloat || f == Format.D24UnormS8Uint;

    static bool IsSrgb (Format f) => f == Format.R8G8B8A8Srgb;

    static uint FormatBytes (Format f) => f switch {
        Format.R8Unorm or Format.R8Uint or Format.R8Sint => 1,
        Format.R32Sfloat or Format.R32Uint or Format.R32Sint => 4,
        Format.R8G8Unorm or Format.R8G8Uint => 2,
        Format.R8G8B8Unorm or Format.R8G8B8Uint => 3,
        Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb or Format.B8G8R8A8Unorm or Format.B8G8R8A8Srgb => 4,
        Format.R16G16B16A16Sfloat => 8,
        Format.R32G32B32A32Sfloat => 16,
        Format.D32Sfloat or Format.D24UnormS8Uint => 4,
        _ => 4,
    };

    static uint MipLevels (uint w, uint h) {
        uint max = Math.Max(w, h);
        uint levels = 1;
        while (max > 1) { max >>= 1; levels++; }
        return levels;
    }

    void EnsureTexAllocated (Tex t, uint w, uint h, uint layers, ImageType type, Format fmt, bool cube, bool cubeArray) {
        bool realloc = t.Img.Handle == 0 || t.AllocW != w || t.AllocH != h || t.AllocLayers != layers || t.Fmt != fmt;
        if (!realloc) return;
        if (t.Img.Handle != 0) {
            Tex old = t;
            t.Views.Clear();
            deferred.Add(() => DestroyTex(old));
            t.Img = default;
            t.Mem = default;
        }
        uint levels = MipLevels(w, h);
        ImageCreateFlags flags = ImageCreateFlags.None;
        if (cubeArray) flags = ImageCreateFlags.CreateCubeCompatibleBit;
        t.Fmt = fmt;
        t.W = w; t.H = h;
        t.Layers = layers;
        t.Levels = levels;
        t.Type = type;
        t.IsCube = cube;
        t.IsCubeArray = cubeArray;
        t.IsDepth = IsDepthFormat(fmt);
        t.AllocW = w; t.AllocH = h; t.AllocLayers = layers; t.AllocLevels = levels;

        ImageUsageFlags usage = ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.ColorAttachmentBit;
        if (t.IsDepth) usage = ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.DepthStencilAttachmentBit;
        (t.Img, t.Mem) = NewImage(fmt, new Extent3D(w, h, 1), levels, layers, type, flags, usage);
        BarrierTex(t, ImageLayout.Undefined, ImageLayout.General,
            PipelineStageFlags.TopOfPipeBit, 0, PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit);
        t.PendingWrite = 0;
    }

    public override unsafe void TexImage2D (TextureTarget target, int level, InternalFormat internalformat,
        uint width, uint height, int border, PixelFormat format, PixelType type, void* pixels) {
        Tex? t = BoundTex(target);
        if (t is null) return;
        int face = IsCubeFace(target) ? (int)(target - TextureTarget.TextureCubeMapPositiveX) : -1;
        bool cube = face >= 0 || FamilyOf(target) == FamilyCube;
        bool cubeArray = FamilyOf(target) == FamilyCubeArray;
        uint layers = cubeArray ? Math.Max(1u, height) : (cube ? 6u : 1u);
        /// GL code may allocate each mip level separately with shrinking dimensions
        /// (Skybox.PrefilterSkybox does). Only level 0 sizes the image; upper levels reuse
        /// that allocation, so the image keeps its full chain instead of being recreated
        /// once per level at ever smaller extents.
        uint baseW = level == 0 ? width : width << level;
        uint baseH = level == 0 ? height : height << level;
        if (t.Img.Handle == 0 || level == 0) {
            EnsureTexAllocated(t, baseW, baseH, layers, cubeArray ? ImageType.Type2D : ImageType.Type2D, MapFormat(internalformat), cube, cubeArray);
        }
        if (level == 0) { t.W = width; t.H = height; }
        if (pixels is null) return;
        if (t.Img.Handle == 0 || level >= (int)t.Levels) { LogOnce($"TexImage2D level {level} outside the allocated {t.Levels} level(s)"); return; }
        int layer = face >= 0 ? face : 0;
        UploadLevel(t, level, layer, 0, 0, width, height, format, type, pixels);
    }

    public override unsafe void TexImage3D (TextureTarget target, int level, InternalFormat internalformat,
        uint width, uint height, uint depth, int border, PixelFormat format, PixelType type, void* pixels) {
        Tex? t = BoundTex(target);
        if (t is null) return;
        bool cubeArray = target == TextureTarget.TextureCubeMapArray;
        if (t.Img.Handle == 0 || level == 0)
            EnsureTexAllocated(t, level == 0 ? width : width << level, level == 0 ? height : height << level,
                depth, ImageType.Type2D, MapFormat(internalformat), false, cubeArray);
        if (level == 0) { t.W = width; t.H = height; }
        if (pixels is null) return;
        if (t.Img.Handle == 0 || level >= (int)t.Levels) { LogOnce($"TexImage3D level {level} outside the allocated {t.Levels} level(s)"); return; }
        for (uint layer = 0; layer < depth; layer++)
            UploadLevel(t, level, (int)layer, 0, 0, width, height, format, type, (byte*)pixels + layer * width * height * PixelBytes(format, type));
    }

    public override unsafe void TexSubImage2D (TextureTarget target, int level, int xoffset, int yoffset,
        uint width, uint height, PixelFormat format, PixelType type, void* pixels) {
        Tex? t = BoundTex(target);
        if (t is null || pixels is null || t.Img.Handle == 0) return;
        int face = IsCubeFace(target) ? (int)(target - TextureTarget.TextureCubeMapPositiveX) : 0;
        UploadLevel(t, level, face, xoffset, yoffset, width, height, format, type, pixels);
    }

    public override void CopyTexSubImage2D (TextureTarget target, int level, int xoffset, int yoffset,
        int x, int y, uint width, uint height) {
        Tex? dst = BoundTex(target);
        FboState? src = ReadFbo();
        if (dst is null || src is null || dst.Img.Handle == 0) return;
        if (!TryResolveColor(src, 0, out Tex srcTex, out int srcLevel, out int srcLayer)) return;
        if (srcTex.Fmt != dst.Fmt) { LogOnce($"CopyTexSubImage2D format mismatch {srcTex.Fmt} -> {dst.Fmt}"); return; }
        EndRenderingQuiet();
        SampleBarrier(srcTex);
        BarrierTex(dst, ImageLayout.General, ImageLayout.General,
            PipelineStageFlags.TopOfPipeBit | PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
            PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit);
        ImageCopy region = new() {
            SrcSubresource = new ImageSubresourceLayers { AspectMask = ImageAspectFlags.ColorBit, MipLevel = (uint)srcLevel, BaseArrayLayer = (uint)srcLayer, LayerCount = 1 },
            DstSubresource = new ImageSubresourceLayers { AspectMask = ImageAspectFlags.ColorBit, MipLevel = (uint)level, BaseArrayLayer = 0, LayerCount = 1 },
            SrcOffset = new Offset3D(x, y, 0),
            DstOffset = new Offset3D(xoffset, yoffset, 0),
            Extent = new Extent3D(width, height, 1),
        };
        vk.CmdCopyImage(CB, srcTex.Img, ImageLayout.General, dst.Img, ImageLayout.General, 1, &region);
        dst.PendingWrite = 1;
    }

    static long PixelBytes (PixelFormat format, PixelType type) => format switch {
        PixelFormat.Rgba => type == PixelType.Float ? 16 : 4,
        PixelFormat.Rgb => type == PixelType.Float ? 12 : 3,
        PixelFormat.Red => type == PixelType.Float ? 4 : 1,
        PixelFormat.RG => type == PixelType.Float ? 8 : 2,
        PixelFormat.Bgra => 4,
        PixelFormat.DepthComponent or PixelFormat.DepthStencil => 4,
        _ => 4,
    };

    /// <summary>Expands 3-channel data to 4 channels matching the internal RGBA format.</summary>
    unsafe void UploadLevel (Tex t, int level, int layer, int x, int y, uint w, uint h, PixelFormat format, PixelType type, void* data) {
        if (t.Img.Handle == 0 || w == 0 || h == 0) return;
        List<Action> free = new();
        byte* src = (byte*)data;
        Format dstFmt = t.Fmt;

        if (format == PixelFormat.Rgb && (dstFmt == Format.R8G8B8A8Unorm || dstFmt == Format.R8G8B8A8Srgb
            || dstFmt == Format.R16G16B16A16Sfloat || dstFmt == Format.R32G32B32A32Sfloat)) {
            bool f = type == PixelType.Float;
            int srcBpp = f ? 12 : 3;
            int dstBpp = f ? 16 : 4;
            nuint count = (nuint)w * h * (nuint)srcBpp;
            byte* tmp = (byte*)NativeMemory.Alloc((nuint)(w * h * dstBpp));
            for (nuint i = 0; i < (nuint)w * h; i++) {
                if (f) {
                    float* s = (float*)(src + i * 12);
                    float* d = (float*)(tmp + i * 16);
                    d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; d[3] = 1f;
                } else {
                    byte* s = src + i * 3;
                    byte* d = tmp + i * 4;
                    d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; d[3] = 255;
                }
            }
            src = tmp;
            free.Add(() => NativeMemory.Free(tmp));
        }

        long bytesPerPixel = PixelBytes(format == PixelFormat.Rgb ? PixelFormat.Rgba : format, type);
        if (format == PixelFormat.Rgb) bytesPerPixel = type == PixelType.Float ? 16 : 4;
        ulong rowBytes = (ulong)w * (ulong)bytesPerPixel;
        ulong total = rowBytes * h;
        if (total == 0) { foreach (var a in free) a(); return; }

        (Buffer staging, ulong offset) = ArenaAlloc(uploadArena, total, 4, "tex");
        System.Buffer.MemoryCopy(src, uploadArena.Mapped + offset, (long)total, (long)total);
        foreach (var a in free) a();

        ImageAspectFlags aspect = t.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
        BufferImageCopy region = new() {
            BufferOffset = offset,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new ImageSubresourceLayers {
                AspectMask = aspect,
                MipLevel = (uint)level,
                BaseArrayLayer = (uint)layer,
                LayerCount = 1,
            },
            ImageOffset = new Offset3D(x, y, 0),
            ImageExtent = new Extent3D(w, h, 1),
        };
        vk.CmdCopyBufferToImage(CB, staging, t.Img, ImageLayout.General, 1, &region);
        t.PendingWrite = 1;
    }

    public override void TexParameter (TextureTarget target, TextureParameterName pname, int param) {
        Tex? t = BoundTex(target);
        if (t is null) return;
        switch (pname) {
        case TextureParameterName.TextureMinFilter: t.MinFilter = (uint)param; break;
        case TextureParameterName.TextureMagFilter: t.MagFilter = (uint)param; break;
        case TextureParameterName.TextureWrapS: t.WrapS = (uint)param; break;
        case TextureParameterName.TextureWrapT: t.WrapT = (uint)param; break;
        case TextureParameterName.TextureMinLod: t.MinLod = param; break;
        case TextureParameterName.TextureMaxLod: t.MaxLod = param; break;
        case TextureParameterName.TextureBaseLevel: break;
        case TextureParameterName.TextureMaxLevel: t.MaxLod = Math.Min(t.MaxLod, param); break;
        case TextureParameterName.TextureCompareMode: t.CompareMode = (uint)param; break;
        case TextureParameterName.TextureCompareFunc: t.CompareFunc = (uint)param; break;
        default: break;
        }
        t.SamplerKey = string.Empty;
    }

    public override void TexParameter (TextureTarget target, TextureParameterName pname, float param) {
        Tex? t = BoundTex(target);
        if (t is null) return;
        if (pname == TextureParameterName.TextureMinLod) t.MinLod = param;
        else if (pname == TextureParameterName.TextureMaxLod) t.MaxLod = param;
        t.SamplerKey = string.Empty;
    }

    public override void TexParameter (TextureTarget target, TextureParameterName pname, float[] param) {
        Tex? t = BoundTex(target);
        if (t is null) return;
        if (pname == TextureParameterName.TextureBorderColor && param.Length >= 4) {
            t.Border = new[] { param[0], param[1], param[2], param[3] };
            t.SamplerKey = string.Empty;
        }
    }

    public override void GenerateMipmap (TextureTarget target) {
        Tex? t = BoundTex(target);
        if (t is null || t.Img.Handle == 0 || t.Levels <= 1) return;
        EndRenderingQuiet();
        BarrierTex(t, ImageLayout.General, ImageLayout.General,
            PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
            PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit);
        CommandBuffer cb = CB;
        uint layers = t.Layers;
        for (uint layer = 0; layer < layers; layer++) {
            for (uint level = 1; level < t.Levels; level++) {
                ImageBlit region = new() {
                    SrcSubresource = new ImageSubresourceLayers { AspectMask = ImageAspectFlags.ColorBit, MipLevel = level - 1, BaseArrayLayer = layer, LayerCount = 1 },
                    DstSubresource = new ImageSubresourceLayers { AspectMask = ImageAspectFlags.ColorBit, MipLevel = level, BaseArrayLayer = layer, LayerCount = 1 },
                    SrcOffsets = new ImageBlit.SrcOffsetsBuffer {
                        Element0 = new Offset3D(0, 0, 0),
                        Element1 = new Offset3D((int)t.LevelW((int)level - 1), (int)t.LevelH((int)level - 1), 1),
                    },
                    DstOffsets = new ImageBlit.DstOffsetsBuffer {
                        Element0 = new Offset3D(0, 0, 0),
                        Element1 = new Offset3D((int)t.LevelW((int)level), (int)t.LevelH((int)level), 1),
                    },
                };
                vk.CmdBlitImage(cb, t.Img, ImageLayout.General, t.Img, ImageLayout.General, 1, &region, Filter.Linear);
            }
        }
        t.PendingWrite = 1;
    }

    public override void GetTexLevelParameter (TextureTarget target, int level, GetTextureParameter pname, out int param) {
        Tex? t = BoundTex(target);
        param = 0;
        if (t is null) return;
        if (pname == GetTextureParameter.TextureWidth) param = (int)t.LevelW(level);
        else if (pname == GetTextureParameter.TextureHeight) param = (int)t.LevelH(level);
    }

    public override unsafe void GetTexImage (TextureTarget target, int level, PixelFormat format, PixelType type, void* pixels) {
        Tex? t = BoundTex(target);
        if (t is null || t.Img.Handle == 0 || pixels is null) return;
        int layer = IsCubeFace(target) ? (int)(target - TextureTarget.TextureCubeMapPositiveX) : 0;
        Readback(t, level, layer, t.IsDepth, 0, 0, t.LevelW(level), t.LevelH(level), format, type, pixels);
    }

    // ============================================================ framebuffers

    FboState? DrawFbo () => currentFbo == 0 ? fbo0 : (fbos.TryGetValue(currentFbo, out FboState? f) ? f : null);
    FboState? ReadFbo () => readFbo == 0 ? fbo0 : (fbos.TryGetValue(readFbo, out FboState? f) ? f : null);

    public override uint GenFramebuffer () {
        uint id = nextFramebuffer++;
        fbos[id] = new FboState { Id = id, DrawSlots = { 0 } };
        fbos[id].DrawSlots.Clear();
        fbos[id].DrawSlots.Add(0);
        for (int i = 0; i < 8; i++) fbos[id].Colors[i] = new Att();
        return id;
    }

    public override void DeleteFramebuffer (uint framebuffer) {
        if (framebuffer == 0) return;
        fbos.Remove(framebuffer);
        if (currentFbo == framebuffer) currentFbo = 0;
        if (readFbo == framebuffer) readFbo = 0;
    }

    public override void BindFramebuffer (FramebufferTarget target, uint framebuffer) {
        FboState? f = framebuffer == 0 ? fbo0 : (fbos.TryGetValue(framebuffer, out FboState? s) ? s : null);
        if (f is null) return;
        if (target == FramebufferTarget.ReadFramebuffer) readFbo = framebuffer;
        else if (target == FramebufferTarget.DrawFramebuffer) currentFbo = framebuffer;
        else { currentFbo = framebuffer; readFbo = framebuffer; }
        if (renderingActive && !RenderTargetMatches(f)) EndRenderingQuiet();
    }

    public override void FramebufferTexture2D (FramebufferTarget target, FramebufferAttachment attachment,
        TextureTarget textarget, uint texture, int level) {
        FboState? f = DrawFbo();
        if (f is null) return;
        Att a = new() { Kind = texture == 0 ? 0 : 1, Id = texture, Level = level };
        if (IsCubeFace(textarget)) { a.Face = (int)(textarget - TextureTarget.TextureCubeMapPositiveX); a.Layer = a.Face; }
        Attach(f, attachment, a);
        if (renderingActive) EndRenderingQuiet();
    }

    public override void FramebufferTextureLayer (FramebufferTarget target, FramebufferAttachment attachment,
        uint texture, int level, int layer) {
        FboState? f = DrawFbo();
        if (f is null) return;
        Attach(f, attachment, new Att { Kind = texture == 0 ? 0 : 1, Id = texture, Level = level, Layer = layer });
        if (renderingActive) EndRenderingQuiet();
    }

    void Attach (FboState f, FramebufferAttachment attachment, Att a) {
        if (attachment >= FramebufferAttachment.ColorAttachment0 && attachment <= FramebufferAttachment.ColorAttachment7) {
            int slot = attachment - FramebufferAttachment.ColorAttachment0;
            f.Colors[slot] = a;
            if (!f.ExplicitDraw && slot == 0) { f.DrawSlots.Clear(); f.DrawSlots.Add(0); }
        } else if (attachment == FramebufferAttachment.DepthAttachment) {
            f.Depth = a;
        } else if (attachment == FramebufferAttachment.StencilAttachment) {
            if (f.Depth.Kind == 0) f.Depth = a;
        } else if (attachment == FramebufferAttachment.DepthStencilAttachment) {
            f.Depth = a;
        }
    }

    public override GLEnum CheckFramebufferStatus (FramebufferTarget target) => GLEnum.FramebufferComplete;

    public override void DrawBuffer (GLEnum buf) => SetDrawBufferEnum(buf, DrawFbo());
    public override void DrawBuffer (DrawBufferMode buf) => SetDrawBufferEnum((GLEnum)buf, DrawFbo());

    void SetDrawBufferEnum (GLEnum buf, FboState? f) {
        if (f is null) return;
        if (renderingActive) EndRenderingQuiet();
        f.ExplicitDraw = true;
        f.DrawSlots.Clear();
        int slot = ParseColorAttachment(buf);
        if (slot >= 0) f.DrawSlots.Add(slot);
    }

    static int ParseColorAttachment (GLEnum e) {
        if (e == GLEnum.None) return -1;
        int v = (int)e;
        const int color0 = 0x8CE0;
        if (v >= color0 && v <= color0 + 7) return v - color0;
        return 0; // Back / Front / Left / Right
    }

    public override void ReadBuffer (GLEnum src) => SetReadBuffer(src, ReadFbo());
    public override void ReadBuffer (ReadBufferMode src) => SetReadBuffer((GLEnum)src, ReadFbo());

    void SetReadBuffer (GLEnum e, FboState? f) {
        if (f is null) return;
        f.ReadNone = e == GLEnum.None;
        int slot = ParseColorAttachment(e);
        if (slot >= 0) f.ReadSlot = slot;
    }

    public override void DrawBuffers (GLEnum[] bufs) {
        FboState? f = DrawFbo();
        if (f is null) return;
        if (renderingActive) EndRenderingQuiet();
        f.ExplicitDraw = true;
        f.DrawSlots.Clear();
        foreach (GLEnum b in bufs) {
            int slot = ParseColorAttachment(b);
            if (slot >= 0) f.DrawSlots.Add(slot);
        }
    }

    public override uint GenRenderbuffer () {
        uint id = nextRenderbuffer++;
        renderbuffers[id] = new Renderbuffer { Id = id };
        return id;
    }

    public override void DeleteRenderbuffer (uint renderbuffer) {
        if (!renderbuffers.TryGetValue(renderbuffer, out Renderbuffer? r)) return;
        renderbuffers.Remove(renderbuffer);
        deferred.Add(() => DestroyRenderbuffer(r));
    }

    public override void BindRenderbuffer (RenderbufferTarget target, uint renderbuffer) => boundRenderbuffer = renderbuffer;

    public override void RenderbufferStorage (RenderbufferTarget target, InternalFormat internalformat, uint width, uint height) {
        if (!renderbuffers.TryGetValue(boundRenderbuffer, out Renderbuffer? r)) return;
        Format fmt = MapFormat(internalformat);
        if (r.Img.Handle != 0 && r.W == width && r.H == height && r.Fmt == fmt) return;
        if (r.Img.Handle != 0) {
            Renderbuffer old = r;
            deferred.Add(() => DestroyRenderbuffer(old));
            r.Img = default; r.Mem = default;
        }
        r.Fmt = fmt;
        r.W = width; r.H = height;
        r.IsDepth = IsDepthFormat(fmt);
        ImageUsageFlags usage = r.IsDepth
            ? ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit
            : ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit;
        (r.Img, r.Mem) = NewImage(fmt, new Extent3D(width, height, 1), 1, 1, ImageType.Type2D, ImageCreateFlags.None, usage);
        BarrieRBRange(r, ImageLayout.Undefined, ImageLayout.General);
        r.View = CreateView(r.Img, fmt, ImageViewType.Type2D, r.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit, 0, 1, 0, 1);
    }

    public override void FramebufferRenderbuffer (FramebufferTarget target, FramebufferAttachment attachment,
        RenderbufferTarget renderbuffertarget, uint renderbuffer) {
        FboState? f = DrawFbo();
        if (f is null) return;
        Attach(f, attachment, new Att { Kind = renderbuffer == 0 ? 0 : 3, Id = renderbuffer, Level = 0 });
        if (renderingActive) EndRenderingQuiet();
    }

    // ============================================================ misc

    public override unsafe void ReadPixels (int x, int y, uint width, uint height, PixelFormat format, PixelType type, void* pixels) {
        FboState? f = ReadFbo();
        if (f is null || pixels is null || width == 0 || height == 0) return;
        if (format == PixelFormat.DepthComponent || format == PixelFormat.DepthStencil) {
            if (!TryResolveDepth(f, out Tex tex, out int level, out int layer)) return;
            Readback(tex, level, layer, true, x, y, width, height, format, type, pixels);
            return;
        }
        int slot = f.ReadNone ? -1 : f.ReadSlot;
        if (slot < 0 || !TryResolveColor(f, slot, out Tex colorTex, out int clevel, out int clayer)) return;
        Readback(colorTex, clevel, clayer, false, x, y, width, height, format, type, pixels);
    }

    public override void BlitFramebuffer (int srcX0, int srcY0, int srcX1, int srcY1,
        int dstX0, int dstY0, int dstX1, int dstY1, ClearBufferMask mask, BlitFramebufferFilter filter) {
        FboState? srcF = ReadFbo();
        FboState? dstF = DrawFbo();
        if (srcF is null || dstF is null) return;

        if ((mask & ClearBufferMask.DepthBufferBit) != 0) {
            if (!TryResolveDepth(srcF, out Tex src, out int sDepthLevel, out int sDepthLayer)) return;
            if (!TryResolveDepth(dstF, out Tex dst, out int dDepthLevel, out int dDepthLayer)) return;
            if (src.Fmt != dst.Fmt || src.Fmt != Format.D24UnormS8Uint) { LogOnce("depth blit requires matching D24S8 images"); return; }
            EndRenderingQuiet();
            SampleBarrier(src);
            BarrierTex(dst, ImageLayout.General, ImageLayout.General,
                PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
                PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit);
            ImageCopy region = new() {
                SrcSubresource = new ImageSubresourceLayers { AspectMask = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, MipLevel = (uint)sDepthLevel, BaseArrayLayer = (uint)sDepthLayer, LayerCount = 1 },
                DstSubresource = new ImageSubresourceLayers { AspectMask = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, MipLevel = (uint)dDepthLevel, BaseArrayLayer = (uint)dDepthLayer, LayerCount = 1 },
                SrcOffset = new Offset3D(Math.Min(srcX0, srcX1), Math.Min(srcY0, srcY1), 0),
                DstOffset = new Offset3D(Math.Min(dstX0, dstX1), Math.Min(dstY0, dstY1), 0),
                Extent = new Extent3D((uint)Math.Abs(srcX1 - srcX0), (uint)Math.Abs(srcY1 - srcY0), 1),
            };
            vk.CmdCopyImage(CB, src.Img, ImageLayout.General, dst.Img, ImageLayout.General, 1, &region);
            dst.PendingWrite = 1;
            return;
        }

        if ((mask & ClearBufferMask.ColorBufferBit) == 0) return;
        if (!TryResolveColor(srcF, srcF.ReadSlot, out Tex srcColor, out int slevel, out int slayer)) return;
        int dstSlot = dstF.DrawSlots.Count > 0 ? dstF.DrawSlots[0] : -1;
        if (dstSlot < 0) return;
        if (!TryResolveColor(dstF, dstSlot, out Tex dstColor, out int dlevel, out int dlayer2)) return;

        SampleBarrier(srcColor);
        EnsureRendering();
        BlitColor(srcColor, slevel, slayer, srcX0, srcY0, srcX1, srcY1, dstColor, dlevel, dlayer2, dstX0, dstY0, dstX1, dstY1,
            filter == BlitFramebufferFilter.Linear);
    }

    // ============================================================ queries

    public override uint GenQuery () => nextQuery++;
    public override void DeleteQuery (uint id) { }
    public override void BeginQuery (QueryTarget target, uint id) { }
    public override void EndQuery (QueryTarget target) { }
    public override void GetQueryObject (uint id, QueryObjectParameterName pname, out int param) => param = pname == QueryObjectParameterName.ResultAvailable ? 1 : 0;
    public override void GetQueryObject (uint id, QueryObjectParameterName pname, out long param) => param = 0;
}
