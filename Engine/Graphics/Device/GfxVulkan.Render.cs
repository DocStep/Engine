using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;
using Image = Silk.NET.Vulkan.Image;
using Sampler = Silk.NET.Vulkan.Sampler;

namespace Engine.Graphics;

/// Rendering-state half of the Vulkan backend: images and views, the deferred dynamic-rendering
/// state machine, blits, clears and readbacks.
public sealed unsafe partial class GfxVulkan {

    Extent2D activeExtent;
    uint activeFboId;
    string activeSignature = string.Empty;
    readonly List<Format> activeColorFormats = new();
    Format activeDepthFormat = Format.Undefined;
    readonly HashSet<string> loggedOnce = new();

    // ------------------------------------------------------------ images

    uint FindMemoryType (uint typeBits, MemoryPropertyFlags props) {
        PhysicalDeviceMemoryProperties mem;
        vk.GetPhysicalDeviceMemoryProperties(physical, &mem);
        for (uint i = 0; i < mem.MemoryTypeCount; i++) {
            if ((typeBits & (1u << (int)i)) == 0) continue;
            if ((mem.MemoryTypes[(int)i].PropertyFlags & props) == props) return i;
        }
        return 0;
    }

    (Image image, DeviceMemory memory) NewImage (Format fmt, Extent3D extent, uint levels, uint layers, ImageType type,
        ImageCreateFlags flags, ImageUsageFlags usage) {
        ImageCreateInfo ci = new() {
            SType = StructureType.ImageCreateInfo,
            Flags = flags,
            ImageType = type,
            Format = fmt,
            Extent = extent,
            MipLevels = levels,
            ArrayLayers = layers,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        Image image;
        Result r = vk.CreateImage(device, in ci, null, &image);
        if (r != Result.Success) throw new Exception($"vkCreateImage failed: {r}");
        MemoryRequirements reqs;
        vk.GetImageMemoryRequirements(device, image, &reqs);
        MemoryAllocateInfo alloc = new() {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = reqs.Size,
            MemoryTypeIndex = FindMemoryType(reqs.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        DeviceMemory mem;
        vk.AllocateMemory(device, in alloc, null, &mem);
        vk.BindImageMemory(device, image, mem, 0);
        return (image, mem);
    }

    (Buffer buffer, DeviceMemory memory) CreateDeviceBuffer (ulong size, BufferUsageFlags usage) {
        BufferCreateInfo ci = new() {
            SType = StructureType.BufferCreateInfo,
            Size = Math.Max(1, size),
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
        };
        Buffer buffer;
        vk.CreateBuffer(device, in ci, null, &buffer);
        MemoryRequirements reqs;
        vk.GetBufferMemoryRequirements(device, buffer, &reqs);
        MemoryAllocateInfo alloc = new() {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = reqs.Size,
            MemoryTypeIndex = FindMemoryType(reqs.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        DeviceMemory mem;
        vk.AllocateMemory(device, in alloc, null, &mem);
        vk.BindBufferMemory(device, buffer, mem, 0);
        return (buffer, mem);
    }

    void CreateHostBuffer (ulong size, BufferUsageFlags usage, out Buffer buffer, out DeviceMemory mem, out byte* mapped) {
        BufferCreateInfo ci = new() {
            SType = StructureType.BufferCreateInfo,
            Size = Math.Max(1, size),
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
        };
        vk.CreateBuffer(device, in ci, null, out buffer);
        MemoryRequirements reqs;
        vk.GetBufferMemoryRequirements(device, buffer, &reqs);
        MemoryAllocateInfo alloc = new() {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = reqs.Size,
            MemoryTypeIndex = FindMemoryType(reqs.MemoryTypeBits, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit),
        };
        vk.AllocateMemory(device, in alloc, null, out mem);
        vk.BindBufferMemory(device, buffer, mem, 0);
        void* ptr;
        vk.MapMemory(device, mem, 0, reqs.Size, 0, &ptr);
        mapped = (byte*)ptr;
    }

    void DestroyTex (Tex t) {
        if (t.Img.Handle != 0) vk.DestroyImage(device, t.Img, null);
        if (t.Mem.Handle != 0) vk.FreeMemory(device, t.Mem, null);
        foreach (ImageView v in t.Views.Values) vk.DestroyImageView(device, v, null);
        t.Views.Clear();
        if (t.Sampler.Handle != 0) vk.DestroySampler(device, t.Sampler, null);
        t.Img = default; t.Mem = default; t.Sampler = default;
    }

    void DestroyRenderbuffer (Renderbuffer r) {
        if (r.View.Handle != 0) vk.DestroyImageView(device, r.View, null);
        if (r.Img.Handle != 0) vk.DestroyImage(device, r.Img, null);
        if (r.Mem.Handle != 0) vk.FreeMemory(device, r.Mem, null);
        r.Img = default; r.Mem = default; r.View = default;
    }

    void DestroyBuf (Buf b) {
        if (b.Base.Handle != 0) vk.DestroyBuffer(device, b.Base, null);
        if (b.BaseMem.Handle != 0) vk.FreeMemory(device, b.BaseMem, null);
    }

    void LogOnce (string message) {
        if (loggedOnce.Add(message)) Log.log($"[Vulkan] {message}", LogType.warning);
    }

    // ------------------------------------------------------------ views

    ImageView GetView (Tex t, int level, int layer, int layerCount, ImageViewType type, bool depthAspect) {
        string key = $"{level}:{layer}:{layerCount}:{(int)type}:{(depthAspect ? 1 : 0)}";
        if (t.Views.TryGetValue(key, out ImageView cached)) return cached;
        ImageAspectFlags aspect = depthAspect && t.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
        ImageView view = CreateView(t.Img, t.Fmt, type, aspect, (uint)level, 1, (uint)layer, (uint)layerCount);
        t.Views[key] = view;
        return view;
    }

    ImageView CreateView (Image image, Format fmt, ImageViewType type, ImageAspectFlags aspect,
        uint baseMip, uint levelCount, uint baseLayer, uint layerCount) {
        ImageViewCreateInfo ci = new() {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = type,
            Format = fmt,
            SubresourceRange = new ImageSubresourceRange {
                AspectMask = aspect,
                BaseMipLevel = baseMip,
                LevelCount = levelCount,
                BaseArrayLayer = baseLayer,
                LayerCount = layerCount,
            },
        };
        ImageView view;
        Result r = vk.CreateImageView(device, in ci, null, &view);
        if (r != Result.Success) throw new Exception($"vkCreateImageView failed: {r}");
        return view;
    }

    ImageView SampleView (Tex t, string samplerType) {
        bool cubeArray = samplerType.Contains("CubeArray");
        bool cube = !cubeArray && samplerType.Contains("Cube");
        if (t.IsCubeArray && cubeArray) return GetView(t, 0, 0, (int)t.Layers, ImageViewType.TypeCubeArray, t.IsDepth);
        if ((t.IsCube || t.IsCubeArray) && cube) return GetView(t, 0, 0, 6, ImageViewType.TypeCube, t.IsDepth);
        return GetView(t, 0, 0, 1, ImageViewType.Type2D, t.IsDepth);
    }

    // ------------------------------------------------------------ barriers

    void BarrierImage (Image image, ImageLayout oldLayout, ImageLayout newLayout,
        PipelineStageFlags srcStage, AccessFlags srcAccess, PipelineStageFlags dstStage, AccessFlags dstAccess,
        ImageAspectFlags aspect, uint baseMip, uint levelCount, uint baseLayer, uint layerCount) {
        ImageMemoryBarrier barrier = new() {
            SType = StructureType.ImageMemoryBarrier,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SubresourceRange = new ImageSubresourceRange {
                AspectMask = aspect,
                BaseMipLevel = baseMip,
                LevelCount = levelCount,
                BaseArrayLayer = baseLayer,
                LayerCount = layerCount,
            },
        };
        vk.CmdPipelineBarrier(CB, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
    }

    void BarrierTex (Tex t, ImageLayout oldLayout, ImageLayout newLayout,
        PipelineStageFlags srcStage, AccessFlags srcAccess, PipelineStageFlags dstStage, AccessFlags dstAccess) =>
        BarrierImage(t.Img, oldLayout, newLayout, srcStage, srcAccess, dstStage, dstAccess,
            t.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit, 0, t.Levels, 0, t.Layers);

    void BarrieRBRange (Renderbuffer r, ImageLayout oldLayout, ImageLayout newLayout) =>
        BarrierImage(r.Img, oldLayout, newLayout, PipelineStageFlags.TopOfPipeBit, 0,
            PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
            r.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit, 0, 1, 0, 1);

    /// Called before a texture is sampled: completes earlier attachment/upload writes.
    void SampleBarrier (Tex t) {
        if (t.PendingWrite == 0) return;
        if (IsActiveAttachment(t)) return;
        ImageAspectFlags aspect = t.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
        if (t.PendingWrite == 2) {
            BarrierImage(t.Img, ImageLayout.General, ImageLayout.General,
                PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
                AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentWriteBit,
                PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.ShaderReadBit,
                aspect, 0, t.Levels, 0, t.Layers);
        } else {
            BarrierImage(t.Img, ImageLayout.General, ImageLayout.General,
                PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit,
                PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit, AccessFlags.ShaderReadBit,
                aspect, 0, t.Levels, 0, t.Layers);
        }
        t.PendingWrite = 0;
    }

    bool IsActiveAttachment (Tex t) {
        if (!renderingActive) return false;
        FboState? f = DrawFbo();
        if (f is null) return false;
        foreach (int slot in f.DrawSlots) {
            Att a = f.Colors[slot];
            if (a.Kind == 1 && a.Id == t.Id) return true;
            if (a.Kind == 2 && ReferenceEquals(t, backbuffer)) return true;
        }
        Att d = f.Depth;
        if (d.Kind == 1) {
            if (!textures.TryGetValue(d.Id, out Tex? dt) || !ReferenceEquals(dt, t)) return false;
            return ReferenceEquals(dt, t);
        }
        return false;
    }

    // ------------------------------------------------------------ backbuffer

    void CreateBackbuffer (uint w, uint h) {
        if (backbuffer is null) return;
        if (w == 0 || h == 0) return;
        if (backbuffer.Img.Handle != 0 && backbuffer.W == w && backbuffer.H == h) return;
        if (backbuffer.Img.Handle != 0) {
            Tex old = backbuffer;
            backbuffer = NewInternalTexture("backbuffer");
            deferred.Add(() => DestroyTex(old));
        }
        Tex b = backbuffer;
        b.Fmt = Format.R8G8B8A8Unorm;
        b.W = w; b.H = h; b.Layers = 1; b.Levels = 1; b.Type = ImageType.Type2D;
        b.AllocW = w; b.AllocH = h; b.AllocLayers = 1; b.AllocLevels = 1;
        b.IsDepth = false;
        (b.Img, b.Mem) = NewImage(b.Fmt, new Extent3D(w, h, 1), 1, 1, ImageType.Type2D, ImageCreateFlags.None,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit);
        BarrierTex(b, ImageLayout.Undefined, ImageLayout.General,
            PipelineStageFlags.TopOfPipeBit, 0, PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit);
        b.PendingWrite = 0;
    }

    void EnsureBackbuffer (uint w, uint h) => CreateBackbuffer(w, h);

    Tex NewInternalTexture (string name) => new() { Id = 0, Fmt = Format.R8G8B8A8Unorm, W = 1, H = 1 };

    // ------------------------------------------------------------ rendering state

    string RenderSignature (FboState f) {
        System.Text.StringBuilder sb = new();
        foreach (int slot in f.DrawSlots) {
            Att a = f.Colors[slot];
            sb.Append(slot).Append(':').Append(a.Kind).Append(':').Append(a.Id).Append(':').Append(a.Level).Append(':').Append(a.Layer).Append(';');
        }
        Att d = f.Depth;
        sb.Append("|d:").Append(d.Kind).Append(':').Append(d.Id).Append(':').Append(d.Level);
        return sb.ToString();
    }

    bool TryResolveColor (FboState f, int slot, out Tex tex, out int level, out int layer) {
        tex = null!; level = 0; layer = 0;
        if (slot < 0 || slot >= f.Colors.Length) return false;
        Att a = f.Colors[slot];
        if (a.Kind == 2) { tex = backbuffer; level = 0; layer = 0; return true; }
        if (a.Kind != 1 || !textures.TryGetValue(a.Id, out Tex? t)) return false;
        tex = t; level = a.Level; layer = a.Layer;
        return true;
    }

    bool TryResolveDepth (FboState f, out Tex tex, out int level, out int layer) {
        tex = null!; level = 0; layer = 0;
        Att a = f.Depth;
        if (a.Kind != 1 || !textures.TryGetValue(a.Id, out Tex? t)) return false;
        tex = t; level = a.Level; layer = a.Layer;
        return true;
    }

    struct AttInfo {
        public ImageView View;
        public Format Fmt;
        public uint W, H;
        public Tex? Tex;
        public bool Depth;
        public Image? Image;
    }

    bool TryAttInfo (Att a, bool depthWanted, out AttInfo info) {
        info = default;
        if (a.Kind == 1 && textures.TryGetValue(a.Id, out Tex? t) && t.Img.Handle != 0) {
            info.View = GetView(t, a.Level, a.Layer, 1, ImageViewType.Type2D, depthWanted && t.IsDepth);
            info.Fmt = t.Fmt;
            info.W = t.LevelW(a.Level); info.H = t.LevelH(a.Level);
            info.Tex = t; info.Depth = depthWanted && t.IsDepth; info.Image = t.Img;
            return true;
        }
        if (a.Kind == 2) {
            Tex b = backbuffer;
            if (b.Img.Handle == 0) return false;
            info.View = GetView(b, 0, 0, 1, ImageViewType.Type2D, false);
            info.Fmt = b.Fmt; info.W = b.W; info.H = b.H; info.Tex = b; info.Image = b.Img;
            return true;
        }
        if (a.Kind == 3 && renderbuffers.TryGetValue(a.Id, out Renderbuffer? r) && r.Img.Handle != 0 && r.View.Handle != 0) {
            info.View = r.View; info.Fmt = r.Fmt; info.W = r.W; info.H = r.H; info.Depth = r.IsDepth; info.Image = r.Img;
            return true;
        }
        return false;
    }

    bool RenderTargetMatches (FboState f) => RenderSignature(f) == activeSignature;

    void EnsureRendering () {
        FboState? f = DrawFbo();
        if (f is null) return;
        string sig = RenderSignature(f);
        if (renderingActive) {
            if (sig == activeSignature) return;
            EndRenderingQuiet();
        }

        List<int> slots = new();
        List<AttInfo> colorInfos = new();
        foreach (int slot in f.DrawSlots) {
            Att a = f.Colors[slot];
            if (a.Kind == 0) continue;
            if (!TryAttInfo(a, false, out AttInfo info)) continue;
            slots.Add(slot);
            colorInfos.Add(info);
        }
        AttInfo depthInfo = default;
        bool hasDepth = f.Depth.Kind != 0 && TryAttInfo(f.Depth, true, out depthInfo);
        if (!hasDepth) depthInfo = default;

        if (colorInfos.Count == 0 && !hasDepth) {
            renderingActive = false;
            activeSignature = sig;
            activeFboId = f.Id;
            activeColorFormats.Clear();
            activeDepthFormat = Format.Undefined;
            return;
        }

        uint width = 0, height = 0;
        foreach (AttInfo info in colorInfos) { width = width == 0 ? info.W : Math.Min(width, info.W); height = height == 0 ? info.H : Math.Min(height, info.H); }
        if (hasDepth) { width = width == 0 ? depthInfo.W : Math.Min(width, depthInfo.W); height = height == 0 ? depthInfo.H : Math.Min(height, depthInfo.H); }
        if (width == 0 || height == 0) return;

        // finish earlier writes on every attachment
        foreach (AttInfo info in colorInfos) {
            if (info.Tex is null) continue;
            FinishAttachmentWritesForRender(info.Tex, false);
        }
        if (hasDepth && depthInfo.Tex is not null) FinishAttachmentWritesForRender(depthInfo.Tex, true);

        RenderingAttachmentInfo[] colors = new RenderingAttachmentInfo[colorInfos.Count];
        for (int i = 0; i < colorInfos.Count; i++) {
            AttInfo info = colorInfos[i];
            int slot = slots[i];
            RenderingAttachmentInfo ra = new() {
                SType = StructureType.RenderingAttachmentInfo,
                ImageView = info.View,
                ImageLayout = ImageLayout.General,
                LoadOp = AttachmentLoadOp.Load,
                StoreOp = AttachmentStoreOp.Store,
            };
            if (pendingColor.TryGetValue(slot, out var pending)) {
                ra.LoadOp = AttachmentLoadOp.Clear;
                if (pending.masked) {
                    ra.LoadOp = AttachmentLoadOp.Load; // cleared by an explicit masked draw below
                } else {
                    ra.ClearValue = new ClearValue {
                        Color = new ClearColorValue {
                            Float32_0 = pending.value[0],
                            Float32_1 = pending.value[1],
                            Float32_2 = pending.value[2],
                            Float32_3 = pending.value[3],
                        },
                    };
                }
            }
            colors[i] = ra;
        }

        RenderingAttachmentInfo depthAttachment = default;
        bool depthClear = pendingDepth.HasValue;
        if (hasDepth) {
            depthAttachment = new RenderingAttachmentInfo {
                SType = StructureType.RenderingAttachmentInfo,
                ImageView = depthInfo.View,
                ImageLayout = ImageLayout.General,
                LoadOp = depthClear ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
                StoreOp = AttachmentStoreOp.Store,
                ClearValue = depthClear ? new ClearValue { DepthStencil = new ClearDepthStencilValue { Depth = pendingDepth!.Value.depth, Stencil = 0 } } : default,
            };
        }

        fixed (RenderingAttachmentInfo* pColors = colors) {
            RenderingInfo info = new() {
                SType = StructureType.RenderingInfo,
                RenderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(width, height) },
                LayerCount = 1,
                ColorAttachmentCount = (uint)colors.Length,
                PColorAttachments = pColors,
                PDepthAttachment = hasDepth ? &depthAttachment : null,
            };
            vk.CmdBeginRendering(CB, in info);
        }

        renderingActive = true;
        activeSignature = sig;
        activeFboId = f.Id;
        activeExtent = new Extent2D(width, height);
        activeColorFormats.Clear();
        foreach (AttInfo info in colorInfos) activeColorFormats.Add(info.Fmt);
        activeDepthFormat = hasDepth ? depthInfo.Fmt : Format.Undefined;

        // masked clears must run inside the render instance
        foreach (var kv in pendingColor) {
            if (!kv.Value.masked) continue;
            int slotIndex = slots.IndexOf(kv.Key);
            if (slotIndex < 0) continue;
            RecordMaskedClear(slotIndex, kv.Value.value, colorMask);
        }
        pendingColor.Clear();
        pendingDepth = null;
    }

    void FinishAttachmentWritesForRender (Tex t, bool depth) {
        ImageAspectFlags aspect = depth && t.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
        PipelineStageFlags dstStage = depth
            ? PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit
            : PipelineStageFlags.ColorAttachmentOutputBit;
        AccessFlags dstAccess = depth ? AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit : AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit;
        if (t.PendingWrite == 2) {
            BarrierImage(t.Img, ImageLayout.General, ImageLayout.General,
                depth ? PipelineStageFlags.LateFragmentTestsBit : PipelineStageFlags.ColorAttachmentOutputBit,
                depth ? AccessFlags.DepthStencilAttachmentWriteBit : AccessFlags.ColorAttachmentWriteBit,
                dstStage, dstAccess, aspect, 0, t.Levels, 0, t.Layers);
        } else if (t.PendingWrite == 1) {
            BarrierImage(t.Img, ImageLayout.General, ImageLayout.General,
                PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, dstStage, dstAccess,
                aspect, 0, t.Levels, 0, t.Layers);
        }
        t.PendingWrite = 2;
    }

    void EndRenderingQuiet () {
        if (!renderingActive) return;
        vk.CmdEndRendering(CB);
        renderingActive = false;
        activeSignature = string.Empty;
    }

    void ConsumePendingClears () {
        if (pendingColor.Count == 0 && !pendingDepth.HasValue) return;
        if (renderingActive) return;
        EnsureRendering();
        if (pendingColor.Count > 0 || pendingDepth.HasValue) { pendingColor.Clear(); pendingDepth = null; }
    }

    void RecordMaskedClear (int slotIndex, float[] color, bool[] mask) {
        EnsureBlitInfrastructure();
        Pipeline pipeline = GetMaskedClearPipeline(slotIndex, mask, activeColorFormats, activeDepthFormat);
        CommandBuffer cb = CB;
        vk.CmdBindPipeline(cb, PipelineBindPoint.Graphics, pipeline);
        Viewport vp = new(0, 0, activeExtent.Width, activeExtent.Height, 0, 1);
        vk.CmdSetViewport(cb, 0, 1, &vp);
        Rect2D sc = new() { Offset = new Offset2D(0, 0), Extent = activeExtent };
        vk.CmdSetScissor(cb, 0, 1, &sc);
        float* push = stackalloc float[4];
        push[0] = color[0]; push[1] = color[1]; push[2] = color[2]; push[3] = color[3];
        vk.CmdPushConstants(cb, blitPipelineLayout, ShaderStageFlags.FragmentBit, 0, 16, push);
        sbyte* entry = (sbyte*)fullscreenEntry;
        vk.CmdDraw(cb, 3, 1, 0, 0);
    }

    // ------------------------------------------------------------ color blit

    void BlitColor (Tex src, int srcLevel, int srcLayer,
        int srcX0, int srcY0, int srcX1, int srcY1,
        Tex dst, int dstLevel, int dstLayer,
        int dstX0, int dstY0, int dstX1, int dstY1, bool linear) {
        EnsureBlitInfrastructure();
        ImageView srcView = GetView(src, srcLevel, srcLayer, 1, ImageViewType.Type2D, src.IsDepth);
        float sw = src.LevelW(srcLevel), sh = src.LevelH(srcLevel);
        float x0 = Math.Min(srcX0, srcX1) / sw, x1 = Math.Max(srcX0, srcX1) / sw;
        float y0 = Math.Min(srcY0, srcY1) / sh, y1 = Math.Max(srcY0, srcY1) / sh;

        int dx = Math.Min(dstX0, dstX1), dy = Math.Min(dstY0, dstY1);
        uint dw = (uint)Math.Abs(dstX1 - dstX0), dh = (uint)Math.Abs(dstY1 - dstY0);
        if (dw == 0 || dh == 0) return;

        Pipeline pipeline = GetBlitPipeline(linear, activeColorFormats, activeDepthFormat);
        CommandBuffer cb = CB;
        vk.CmdBindPipeline(cb, PipelineBindPoint.Graphics, pipeline);
        Viewport vp = new(dx, dy, dw, dh, 0, 1);
        vk.CmdSetViewport(cb, 0, 1, &vp);
        Rect2D sc = new() { Offset = new Offset2D(dx, dy), Extent = new Extent2D(dw, dh) };
        vk.CmdSetScissor(cb, 0, 1, &sc);

        Sampler sampler = GetSimpleSampler(linear);
        DescriptorSet set = AllocateOneSamplerSet(srcView, sampler);
        vk.CmdBindDescriptorSets(cb, PipelineBindPoint.Graphics, blitPipelineLayout, 0, 1, &set, 0, null);

        float* push = stackalloc float[4];
        push[0] = x0; push[1] = y0; push[2] = x1; push[3] = y1;
        vk.CmdPushConstants(cb, blitPipelineLayout, ShaderStageFlags.FragmentBit, 0, 16, push);
        vk.CmdDraw(cb, 3, 1, 0, 0);
    }

    // ------------------------------------------------------------ readback

    void FlushForReadback () {
        if (inFrame) {
            EndRenderingQuiet();
            vk.EndCommandBuffer(frameCmd);
            frameOpen = false;
            Submit(frameCmd, imageWaitPending, false, frameFence);
            imageWaitPending = false;
            vk.QueueWaitIdle(queue);
            RunDeferred();
            ResetArena(uploadArena);
            ResetArena(uniformArena);
            ClearDescriptorCaches();
            bufferEpoch++;
            vk.ResetCommandPool(device, framePool, CommandPoolResetFlags.None);
            BeginCmd(frameCmd);
            frameOpen = true;
        } else {
            FlushSetup();
            vk.QueueWaitIdle(queue);
            setupOpen = false;
            vk.ResetCommandPool(device, setupPool, CommandPoolResetFlags.None);
            BeginCmd(setupCmd);
            setupOpen = true;
        }
    }

    void FinishReadback () {
        if (inFrame) {
            vk.EndCommandBuffer(frameCmd);
            frameOpen = false;
            Submit(frameCmd, false, false, frameFence);
            vk.QueueWaitIdle(queue);
            RunDeferred();
            ResetArena(uploadArena);
            ResetArena(uniformArena);
            ClearDescriptorCaches();
            bufferEpoch++;
            vk.ResetCommandPool(device, framePool, CommandPoolResetFlags.None);
            BeginCmd(frameCmd);
            frameOpen = true;
        } else {
            FlushSetup();
        }
    }

    void EnsureReadbackTargets (uint w, uint h) {
        if (readbackImage.Handle == 0 || readbackW != w || readbackH != h) {
            if (readbackView.Handle != 0) vk.DestroyImageView(device, readbackView, null);
            if (readbackImage.Handle != 0) vk.DestroyImage(device, readbackImage, null);
            if (readbackImageMem.Handle != 0) vk.FreeMemory(device, readbackImageMem, null);
            readbackW = w; readbackH = h;
            (readbackImage, readbackImageMem) = NewImage(Format.R32G32B32A32Sfloat, new Extent3D(w, h, 1), 1, 1,
                ImageType.Type2D, ImageCreateFlags.None,
                ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferSrcBit);
            readbackView = CreateView(readbackImage, Format.R32G32B32A32Sfloat, ImageViewType.Type2D,
                ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            BarrierImage(readbackImage, ImageLayout.Undefined, ImageLayout.General,
                PipelineStageFlags.TopOfPipeBit, 0, PipelineStageFlags.AllCommandsBit,
                AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
                ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        }
        ulong bytes = (ulong)w * h * 16;
        if (readbackBuffer.Handle == 0 || readbackBufferSize < bytes) {
            EnsureReadbackBuffer(bytes);
        }
    }

    void EnsureReadbackBuffer (ulong bytes) {
        if (readbackBuffer.Handle != 0) {
            Buffer old = readbackBuffer;
            DeviceMemory oldMem = readbackBufferMem;
            vk.UnmapMemory(device, oldMem);
            vk.DestroyBuffer(device, old, null);
            vk.FreeMemory(device, oldMem, null);
        }
        ulong size = Math.Max(bytes, 1UL);
        CreateHostBuffer(size, BufferUsageFlags.TransferDstBit,
            out readbackBuffer, out readbackBufferMem, out readbackMapped);
        readbackBufferSize = size;
    }

    unsafe void Readback (Tex src, int level, int layer, bool depth, int x, int y, uint w, uint h,
        PixelFormat format, PixelType type, void* pixels) {
        if (w == 0 || h == 0) return;
        FlushForReadback();
        EnsureReadbackTargets(w, h);
        CommandBuffer cb = CB;

        ImageView srcView = GetView(src, level, layer, 1, ImageViewType.Type2D, depth);
        SampleBarrier(src);

        // finish the previous readback's copy before reusing the temp image as an attachment
        BarrierImage(readbackImage, ImageLayout.General, ImageLayout.General,
            PipelineStageFlags.TransferBit | PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.TransferWriteBit | AccessFlags.ColorAttachmentWriteBit,
            PipelineStageFlags.ColorAttachmentOutputBit,
            AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit,
            ImageAspectFlags.ColorBit, 0, 1, 0, 1);

        EnsureBlitInfrastructure();
        RenderingAttachmentInfo color = new() {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = readbackView,
            ImageLayout = ImageLayout.General,
            LoadOp = AttachmentLoadOp.Load,
            StoreOp = AttachmentStoreOp.Store,
        };
        RenderingInfo info = new() {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(w, h) },
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &color,
        };
        vk.CmdBeginRendering(cb, in info);

        List<Format> formats = new() { Format.R32G32B32A32Sfloat };
        Pipeline pipeline = GetBlitPipeline(false, formats, Format.Undefined);
        vk.CmdBindPipeline(cb, PipelineBindPoint.Graphics, pipeline);
        Viewport vp = new(0, 0, w, h, 0, 1);
        vk.CmdSetViewport(cb, 0, 1, &vp);
        Rect2D sc = new() { Offset = new Offset2D(0, 0), Extent = new Extent2D(w, h) };
        vk.CmdSetScissor(cb, 0, 1, &sc);

        Sampler nearest = GetSimpleSampler(false);
        DescriptorSet set = AllocateOneSamplerSet(srcView, nearest);
        vk.CmdBindDescriptorSets(cb, PipelineBindPoint.Graphics, blitPipelineLayout, 0, 1, &set, 0, null);

        float sw = src.LevelW(level), sh = src.LevelH(level);
        float* push = stackalloc float[4];
        push[0] = x / sw; push[1] = y / sh; push[2] = (x + w) / sw; push[3] = (y + h) / sh;
        vk.CmdPushConstants(cb, blitPipelineLayout, ShaderStageFlags.FragmentBit, 0, 16, push);
        vk.CmdDraw(cb, 3, 1, 0, 0);
        vk.CmdEndRendering(cb);

        BarrierImage(readbackImage, ImageLayout.General, ImageLayout.TransferSrcOptimal,
            PipelineStageFlags.ColorAttachmentOutputBit, AccessFlags.ColorAttachmentWriteBit,
            PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit,
            ImageAspectFlags.ColorBit, 0, 1, 0, 1);

        BufferImageCopy region = new() {
            BufferOffset = 0,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new ImageSubresourceLayers {
                AspectMask = ImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            ImageOffset = new Offset3D(0, 0, 0),
            ImageExtent = new Extent3D(w, h, 1),
        };
        vk.CmdCopyImageToBuffer(cb, readbackImage, ImageLayout.TransferSrcOptimal, readbackBuffer, 1, &region);

        FinishReadback();

        ConvertReadback(format, type, w, h, pixels);
    }

    unsafe void ConvertReadback (PixelFormat format, PixelType type, uint w, uint h, void* dst) {
        float* f = (float*)readbackMapped;
        bool asFloat = type == PixelType.Float;
        switch (format) {
        case PixelFormat.Rgba: {
            int outBpp = asFloat ? 16 : 4;
            for (uint row = 0; row < h; row++) {
                float* srcRow = f + (ulong)row * w * 4UL;
                byte* dstRow = (byte*)dst + (ulong)row * w * (ulong)outBpp;
                for (uint col = 0; col < w; col++) {
                    if (asFloat) {
                        float* d = (float*)(dstRow + col * 16);
                        d[0] = srcRow[col * 4]; d[1] = srcRow[col * 4 + 1];
                        d[2] = srcRow[col * 4 + 2]; d[3] = srcRow[col * 4 + 3];
                    } else {
                        byte* d = dstRow + col * 4;
                        d[0] = ToByte(srcRow[col * 4]); d[1] = ToByte(srcRow[col * 4 + 1]);
                        d[2] = ToByte(srcRow[col * 4 + 2]); d[3] = ToByte(srcRow[col * 4 + 3]);
                    }
                }
            }
            break;
        }
        case PixelFormat.Rgb: {
            int outBpp = asFloat ? 12 : 3;
            for (uint row = 0; row < h; row++) {
                float* srcRow = f + (ulong)row * w * 4UL;
                byte* dstRow = (byte*)dst + (ulong)row * w * (ulong)outBpp;
                for (uint col = 0; col < w; col++) {
                    if (asFloat) {
                        float* d = (float*)(dstRow + col * 12);
                        d[0] = srcRow[col * 4]; d[1] = srcRow[col * 4 + 1]; d[2] = srcRow[col * 4 + 2];
                    } else {
                        byte* d = dstRow + col * 3;
                        d[0] = ToByte(srcRow[col * 4]); d[1] = ToByte(srcRow[col * 4 + 1]); d[2] = ToByte(srcRow[col * 4 + 2]);
                    }
                }
            }
            break;
        }
        default: { // Red / DepthComponent / DepthStencil / Rg
            int channels = format == PixelFormat.RG ? 2 : 1;
            int outBpp = asFloat ? 4 * channels : channels;
            for (uint row = 0; row < h; row++) {
                float* srcRow = f + (ulong)row * w * 4UL;
                byte* dstRow = (byte*)dst + (ulong)row * w * (ulong)outBpp;
                for (uint col = 0; col < w; col++) {
                    if (asFloat) {
                        float* d = (float*)(dstRow + col * outBpp);
                        for (int c = 0; c < channels; c++) d[c] = srcRow[col * 4 + c];
                    } else {
                        byte* d = dstRow + col * channels;
                        for (int c = 0; c < channels; c++) d[c] = ToByte(srcRow[col * 4 + c]);
                    }
                }
            }
            break;
        }
        }
    }

    static byte ToByte (float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);
}
