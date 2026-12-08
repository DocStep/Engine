using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Silk.NET.OpenGL;
using Silk.NET.Shaderc;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;
using Image = Silk.NET.Vulkan.Image;
using Sampler = Silk.NET.Vulkan.Sampler;

namespace Engine.Graphics;

/// Shader half of the Vulkan backend: GLSL->SPIR-V translation, program reflection, uniforms,
/// descriptor sets and pipeline caches (including the internal fullscreen clear/blit pipelines).
public sealed unsafe partial class GfxVulkan {

    // ------------------------------------------------------------ fields

    Shaderc shaderc = null!;
    Compiler* shaderCompiler;
    CompileOptions* shaderOptions;
    bool shaderToolsReady;

    ShaderModule fullscreenModule;
    ShaderModule blitFragmentModule;
    ShaderModule clearFragmentModule;
    IntPtr fullscreenEntry;
    DescriptorSetLayout blitSetLayout;
    PipelineLayout blitPipelineLayout;

    Sampler simpleNearest, simpleLinear;
    bool simpleSamplerReady;

    readonly Dictionary<string, Pipeline> pipelines = new();
    readonly Dictionary<string, DescriptorSet> descriptorCache = new();

    DescriptorPool descriptorPool;
    bool descriptorPoolReady;

    sealed class Member {
        public string Name = "";
        public string GlslType = "";
        public int Offset;
        public int ElemSize;
        public int Stride;
        public int Count = 1;
        public UniformType Type;
        public bool Sampler;
        public int Binding;
    }

    sealed class Prog {
        public uint Id;
        public int Linked;
        public string Log = "";
        public readonly Dictionary<ShaderType, string> Sources = new();
        public readonly List<ShaderModule> Modules = new();
        public readonly Dictionary<string, Member> Members = new();
        public readonly List<Member> Active = new();
        public readonly Dictionary<string, Member> Samplers = new();
        public readonly Dictionary<int, int> SamplerUnits = new();
        public byte[] Data = Array.Empty<byte>();
        public int Size;
        public bool HasUbo;
        public DescriptorSetLayout SetLayout;
        public PipelineLayout Layout;
        public bool HasSetLayout;
    }

    sealed class ShaderObj {
        public uint Id;
        public ShaderType Type;
        public string Source = "";
    }

    readonly Dictionary<uint, ShaderObj> shaders = new();

    // ------------------------------------------------------------ init

    void CreateDescriptorPools () {
        DescriptorPoolSize[] sizes = {
            new() { Type = DescriptorType.UniformBufferDynamic, DescriptorCount = 2048 },
            new() { Type = DescriptorType.CombinedImageSampler, DescriptorCount = 8192 },
        };
        DescriptorPoolCreateInfo ci = new() {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 2048,
            PoolSizeCount = (uint)sizes.Length,
        };
        fixed (DescriptorPoolSize* p = sizes) {
            ci.PPoolSizes = p;
            vk.CreateDescriptorPool(device, in ci, null, out descriptorPool);
        }
        descriptorPoolReady = true;
    }

    void ClearDescriptorCaches () {
        if (descriptorPoolReady) vk.ResetDescriptorPool(device, descriptorPool, 0);
        descriptorCache.Clear();
    }

    void EnsureBlitInfrastructure () {
        if (fullscreenModule.Handle != 0) return;
        CreateInternalPipelines();
    }

    void CreateInternalPipelines () {
        if (fullscreenModule.Handle != 0) return;
        shaderc = Shaderc.GetApi();
        shaderCompiler = shaderc.CompilerInitialize();
        shaderOptions = shaderc.CompileOptionsInitialize();
        shaderc.CompileOptionsSetTargetEnv(shaderOptions, TargetEnv.Vulkan, (uint)EnvVersion.Vulkan13);
        shaderc.CompileOptionsSetOptimizationLevel(shaderOptions, OptimizationLevel.Zero);
        shaderc.CompileOptionsSetAutoMapLocations(shaderOptions, true);
        shaderToolsReady = true;
        fullscreenEntry = Marshal.StringToHGlobalAnsi("main");

        const string vertexSource = """
            #version 450
            layout(location = 0) out vec2 vUV;
            void main () {
                vec2 p = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
                vUV = p;
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
            """;
        const string blitSource = """
            #version 450
            layout(set = 0, binding = 0) uniform sampler2D uSrc;
            layout(push_constant) uniform PC { vec4 rect; } pc;
            layout(location = 0) in vec2 vUV;
            layout(location = 0) out vec4 oColor;
            void main () {
                oColor = texture(uSrc, mix(pc.rect.xy, pc.rect.zw, vUV));
            }
            """;
        const string clearSource = """
            #version 450
            layout(push_constant) uniform PC { vec4 color; } pc;
            layout(location = 0) out vec4 oColor;
            void main () { oColor = pc.color; }
            """;

        fullscreenModule = CompileModule(vertexSource, ShaderKind.GlslVertexShader, "fullscreen.vert");
        blitFragmentModule = CompileModule(blitSource, ShaderKind.GlslFragmentShader, "blit.frag");
        clearFragmentModule = CompileModule(clearSource, ShaderKind.GlslFragmentShader, "clear.frag");

        DescriptorSetLayoutBinding binding = new() {
            Binding = 0,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit,
        };
        DescriptorSetLayoutCreateInfo layoutInfo = new() {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 1,
            PBindings = &binding,
        };
        vk.CreateDescriptorSetLayout(device, in layoutInfo, null, out blitSetLayout);

        PushConstantRange range = new() { StageFlags = ShaderStageFlags.FragmentBit, Offset = 0, Size = 16 };
        DescriptorSetLayout blitLayout = blitSetLayout;
        PipelineLayoutCreateInfo plInfo = new() {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &blitLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &range,
        };
        vk.CreatePipelineLayout(device, in plInfo, null, out blitPipelineLayout);

        InitializeFallbackTexture();
    }

    ShaderModule CompileModule (string source, ShaderKind kind, string name) {
        byte[] spv = CompileSpirv(source, kind, name, out string error);
        if (spv.Length == 0) throw new Exception($"[Vulkan] internal shader '{name}' failed: {error}");
        fixed (byte* p = spv) {
            ShaderModuleCreateInfo ci = new() {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spv.Length,
                PCode = (uint*)p,
            };
            vk.CreateShaderModule(device, in ci, null, out ShaderModule module);
            return module;
        }
    }

    byte[] CompileSpirv (string source, ShaderKind kind, string name, out string error) {
        error = string.Empty;
        if (!shaderToolsReady) {
            shaderc = Shaderc.GetApi();
            shaderCompiler = shaderc.CompilerInitialize();
            shaderOptions = shaderc.CompileOptionsInitialize();
            shaderc.CompileOptionsSetTargetEnv(shaderOptions, TargetEnv.Vulkan, (uint)EnvVersion.Vulkan13);
            shaderc.CompileOptionsSetOptimizationLevel(shaderOptions, OptimizationLevel.Zero);
            shaderc.CompileOptionsSetAutoMapLocations(shaderOptions, true);
            shaderToolsReady = true;
        }
        CompilationResult* result = shaderc.CompileIntoSpv(shaderCompiler, source,
            (UIntPtr)Encoding.UTF8.GetByteCount(source), kind, name, "main", shaderOptions);
        CompilationStatus status = shaderc.ResultGetCompilationStatus(result);
        if (status != CompilationStatus.Success) {
            error = shaderc.ResultGetErrorMessageS(result);
            shaderc.ResultRelease(result);
            return Array.Empty<byte>();
        }
        UIntPtr length = shaderc.ResultGetLength(result);
        byte* bytes = shaderc.ResultGetBytes(result);
        byte[] spv = new byte[(int)length];
        new Span<byte>(bytes, (int)length).CopyTo(spv);
        shaderc.ResultRelease(result);
        return spv;
    }

    void InitializeFallbackTexture () {
        Tex t = fallbackTexture;
        t.Fmt = Format.R8G8B8A8Unorm;
        t.W = 1; t.H = 1; t.Layers = 1; t.Levels = 1; t.Type = ImageType.Type2D;
        t.AllocW = 1; t.AllocH = 1; t.AllocLayers = 1; t.AllocLevels = 1;
        (t.Img, t.Mem) = NewImage(Format.R8G8B8A8Unorm, new Extent3D(1, 1, 1), 1, 1, ImageType.Type2D,
            ImageCreateFlags.None, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit);
        BarrierTex(t, ImageLayout.Undefined, ImageLayout.General,
            PipelineStageFlags.TopOfPipeBit, 0, PipelineStageFlags.AllCommandsBit,
            AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit);
        /// A 1x1 RGBA texel is four bytes; uploading a single byte reads past it and
        /// leaves the rest of the texel uninitialized.
        byte* texel = stackalloc byte[4] { 255, 255, 255, 255 };
        UploadLevel(t, 0, 0, 0, 0, 1, 1, PixelFormat.Rgba, PixelType.UnsignedByte, texel);
    }

    Sampler CreateSimpleSampler (bool linear) {
        SamplerCreateInfo ci = new() {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = linear ? Filter.Linear : Filter.Nearest,
            MinFilter = linear ? Filter.Linear : Filter.Nearest,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MaxLod = 0,
        };
        vk.CreateSampler(device, in ci, null, out Sampler sampler);
        return sampler;
    }

    Sampler GetSimpleSampler (bool linear) {
        if (!simpleSamplerReady) {
            simpleNearest = CreateSimpleSampler(false);
            simpleLinear = CreateSimpleSampler(true);
            simpleSamplerReady = true;
        }
        return linear ? simpleLinear : simpleNearest;
    }

    DescriptorSet AllocateOneSamplerSet (ImageView view, Sampler sampler) {
        DescriptorSetLayout layout = blitSetLayout;
        DescriptorSetAllocateInfo alloc = new() {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = descriptorPool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout,
        };
        Result ar = vk.AllocateDescriptorSets(device, in alloc, out DescriptorSet set);
        DescriptorImageInfo image = new() { Sampler = sampler, ImageView = view, ImageLayout = ImageLayout.General };
        WriteDescriptorSet write = new() {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &image,
        };
        vk.UpdateDescriptorSets(device, 1, &write, 0, null);
        return set;
    }

    // ------------------------------------------------------------ internal pipelines

    Pipeline GetBlitPipeline (bool linear, List<Format> formats, Format depth) {
        string key = $"blit|{linear}|{depth}|{FormatKey(formats)}|0";
        if (pipelines.TryGetValue(key, out Pipeline cached)) return cached;
        Pipeline pipeline = BuildFullscreenPipeline(key, blitFragmentModule, formats, depth,
            blend: false, mask: ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit, clearIndex: -1);
        return pipeline;
    }

    Pipeline GetMaskedClearPipeline (int slotIndex, bool[] mask, List<Format> formats, Format depth) {
        uint bits = 0;
        if (mask[0]) bits |= (uint)ColorComponentFlags.RBit;
        if (mask[1]) bits |= (uint)ColorComponentFlags.GBit;
        if (mask[2]) bits |= (uint)ColorComponentFlags.BBit;
        if (mask[3]) bits |= (uint)ColorComponentFlags.ABit;
        string key = $"clear|{depth}|{FormatKey(formats)}|{slotIndex}|{bits}";
        if (pipelines.TryGetValue(key, out Pipeline cached)) return cached;
        return BuildFullscreenPipeline(key, clearFragmentModule, formats, depth,
            blend: false, mask: (ColorComponentFlags)bits, clearIndex: slotIndex);
    }

    static string FormatKey (List<Format> formats) {
        StringBuilder sb = new();
        foreach (Format f in formats) sb.Append((int)f).Append(',');
        return sb.ToString();
    }

    Pipeline BuildFullscreenPipeline (string key, ShaderModule fragment, List<Format> formats, Format depth,
        bool blend, ColorComponentFlags mask, int clearIndex) {
        PipelineShaderStageCreateInfo[] stages = new PipelineShaderStageCreateInfo[2];
        stages[0] = new() {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Stage = ShaderStageFlags.VertexBit,
            Module = fullscreenModule,
            PName = (byte*)fullscreenEntry,
        };
        stages[1] = new() {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Stage = ShaderStageFlags.FragmentBit,
            Module = fragment,
            PName = (byte*)fullscreenEntry,
        };
        PipelineVertexInputStateCreateInfo vertexInput = new() { SType = StructureType.PipelineVertexInputStateCreateInfo };
        PipelineInputAssemblyStateCreateInfo inputAssembly = new() {
            SType = StructureType.PipelineInputAssemblyStateCreateInfo,
            Topology = PrimitiveTopology.TriangleList,
        };
        PipelineViewportStateCreateInfo viewportState = new() {
            SType = StructureType.PipelineViewportStateCreateInfo,
            ViewportCount = 1,
            ScissorCount = 1,
        };
        PipelineRasterizationStateCreateInfo raster = new() {
            SType = StructureType.PipelineRasterizationStateCreateInfo,
            PolygonMode = Silk.NET.Vulkan.PolygonMode.Fill,
            CullMode = CullModeFlags.None,
            FrontFace = Silk.NET.Vulkan.FrontFace.CounterClockwise,
            LineWidth = 1,
        };
        PipelineMultisampleStateCreateInfo multisample = new() {
            SType = StructureType.PipelineMultisampleStateCreateInfo,
            RasterizationSamples = SampleCountFlags.Count1Bit,
        };
        PipelineDepthStencilStateCreateInfo depthState = new() {
            SType = StructureType.PipelineDepthStencilStateCreateInfo,
            DepthTestEnable = false,
            DepthWriteEnable = false,
            DepthCompareOp = CompareOp.Always,
            StencilTestEnable = false,
        };
        PipelineColorBlendAttachmentState[] blendAttachments = new PipelineColorBlendAttachmentState[Math.Max(1, formats.Count)];
        for (int i = 0; i < formats.Count; i++) {
            blendAttachments[i] = new() {
                BlendEnable = blend,
                SrcColorBlendFactor = BlendFactor.One,
                DstColorBlendFactor = BlendFactor.Zero,
                ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.Zero,
                AlphaBlendOp = BlendOp.Add,
                ColorWriteMask = clearIndex < 0 || i == clearIndex ? mask : 0,
            };
        }
        PipelineColorBlendStateCreateInfo colorBlend = new() {
            SType = StructureType.PipelineColorBlendStateCreateInfo,
            AttachmentCount = (uint)formats.Count,
        };
        DynamicState[] dynamic = { DynamicState.Viewport, DynamicState.Scissor };
        PipelineDynamicStateCreateInfo dynamicState = new() {
            SType = StructureType.PipelineDynamicStateCreateInfo,
            DynamicStateCount = (uint)dynamic.Length,
        };
        fixed (PipelineColorBlendAttachmentState* pBlend = blendAttachments)
        fixed (DynamicState* pDynamic = dynamic)
        fixed (PipelineShaderStageCreateInfo* pStageArr = stages)
        fixed (Format* pFormats = formats.ToArray()) {
            colorBlend.PAttachments = pBlend;
            dynamicState.PDynamicStates = pDynamic;
            PipelineRenderingCreateInfo rendering = new() {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = (uint)formats.Count,
                PColorAttachmentFormats = pFormats,
                DepthAttachmentFormat = depth,
                StencilAttachmentFormat = Format.Undefined,
            };
            GraphicsPipelineCreateInfo ci = new() {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &rendering,
                StageCount = 2,
                PStages = pStageArr,
                PVertexInputState = &vertexInput,
                PInputAssemblyState = &inputAssembly,
                PViewportState = &viewportState,
                PRasterizationState = &raster,
                PMultisampleState = &multisample,
                PDepthStencilState = &depthState,
                PColorBlendState = &colorBlend,
                PDynamicState = &dynamicState,
                Layout = blitPipelineLayout,
            };
            Pipeline pipeline;
            Result r = vk.CreateGraphicsPipelines(device, default, 1, &ci, null, &pipeline);
            if (r != Result.Success) throw new Exception($"[Vulkan] fullscreen pipeline failed: {r}");
            pipelines[key] = pipeline;
            return pipeline;
        }
    }

    // ------------------------------------------------------------ graphics pipelines

    Pipeline GetGraphicsPipeline (Prog p, PrimitiveTopology topology, Vao vao) {
        StringBuilder sb = new();
        sb.Append("g|").Append(p.Id).Append('|').Append((int)topology).Append('|');
        foreach (var kv in SortedAttribs(vao)) {
            if (!vao.Enabled.Contains(kv.Key) || kv.Value.Buffer == 0) continue;
            (Format fmt, uint size) = AttribFormat(kv.Value.Size, kv.Value.Type, kv.Value.Normalized);
            sb.Append(kv.Key).Append(':').Append((int)fmt).Append(':').Append(kv.Value.Stride).Append(':').Append(kv.Value.Divisor).Append(';');
        }
        sb.Append('|').Append(FormatKey(activeColorFormats)).Append('|').Append((int)activeDepthFormat).Append('|');
        sb.Append(blend).Append((int)blendSrc).Append((int)blendDst).Append('|');
        sb.Append(cull).Append((int)cullFace).Append((int)frontFace).Append('|');
        sb.Append(depthTest).Append((int)depthFunc).Append(depthMask).Append('|');
        sb.Append(polygonMode).Append(polygonOffset).Append('|').Append(depthClamp).Append('|');
        sb.Append(colorMask[0]).Append(colorMask[1]).Append(colorMask[2]).Append(colorMask[3]);
        string key = sb.ToString();
        if (pipelines.TryGetValue(key, out Pipeline cached)) return cached;
        Pipeline pipeline = CreateGraphicsPipeline(p, topology, vao, key);
        pipelines[key] = pipeline;
        return pipeline;
    }

    Pipeline CreateGraphicsPipeline (Prog p, PrimitiveTopology topology, Vao vao, string key) {
        List<PipelineShaderStageCreateInfo> stages = new();
        foreach (ShaderModule module in p.Modules) {
            bool vertex = p.Modules.IndexOf(module) == 0;
            stages.Add(new PipelineShaderStageCreateInfo {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = vertex ? ShaderStageFlags.VertexBit : ShaderStageFlags.FragmentBit,
                Module = module,
                PName = (byte*)fullscreenEntry,
            });
        }
        if (stages.Count == 0) throw new Exception("[Vulkan] program has no modules");

        List<VertexInputBindingDescription> bindings = new();
        List<VertexInputAttributeDescription> attributes = new();
        foreach (var kv in SortedAttribs(vao)) {
            if (!vao.Enabled.Contains(kv.Key) || kv.Value.Buffer == 0) continue;
            VaoAttr a = kv.Value;
            (Format fmt, uint size) = AttribFormat(a.Size, a.Type, a.Normalized);
            bindings.Add(new VertexInputBindingDescription {
                Binding = kv.Key,
                Stride = Math.Max(a.Stride, size),
                InputRate = a.Divisor > 0 ? VertexInputRate.Instance : VertexInputRate.Vertex,
            });
            attributes.Add(new VertexInputAttributeDescription {
                Location = kv.Key,
                Binding = kv.Key,
                Format = fmt,
                Offset = 0,
            });
        }

        PipelineVertexInputStateCreateInfo vertexInput = new() { SType = StructureType.PipelineVertexInputStateCreateInfo };
        PipelineInputAssemblyStateCreateInfo inputAssembly = new() {
            SType = StructureType.PipelineInputAssemblyStateCreateInfo,
            Topology = topology,
            PrimitiveRestartEnable = false,
        };
        PipelineViewportStateCreateInfo viewportState = new() {
            SType = StructureType.PipelineViewportStateCreateInfo,
            ViewportCount = 1,
            ScissorCount = 1,
        };
        bool lineMode = polygonMode == (uint)GLEnum.Line;
        CullModeFlags cullMode = !cull ? CullModeFlags.None : cullFace switch {
            TriangleFace.Front => CullModeFlags.FrontBit,
            TriangleFace.FrontAndBack => CullModeFlags.FrontAndBack,
            _ => CullModeFlags.BackBit,
        };
        PipelineRasterizationStateCreateInfo raster = new() {
            SType = StructureType.PipelineRasterizationStateCreateInfo,
            DepthClampEnable = depthClamp,
            RasterizerDiscardEnable = false,
            PolygonMode = lineMode ? Silk.NET.Vulkan.PolygonMode.Line : Silk.NET.Vulkan.PolygonMode.Fill,
            CullMode = cullMode,
            FrontFace = frontFace == FrontFaceDirection.CW ? Silk.NET.Vulkan.FrontFace.CounterClockwise : Silk.NET.Vulkan.FrontFace.Clockwise,
            DepthBiasEnable = polygonOffset,
            LineWidth = 1,
        };
        PipelineMultisampleStateCreateInfo multisample = new() {
            SType = StructureType.PipelineMultisampleStateCreateInfo,
            RasterizationSamples = SampleCountFlags.Count1Bit,
            SampleShadingEnable = false,
            MinSampleShading = 1,
        };
        bool hasDepth = activeDepthFormat != Format.Undefined;
        bool depthTestOn = depthTest && hasDepth;
        PipelineDepthStencilStateCreateInfo depthState = new() {
            SType = StructureType.PipelineDepthStencilStateCreateInfo,
            DepthTestEnable = depthTestOn,
            DepthWriteEnable = depthTestOn && depthMask,
            DepthCompareOp = MapDepthFunc(depthFunc),
            DepthBoundsTestEnable = false,
            StencilTestEnable = false,
        };
        PipelineColorBlendAttachmentState[] blendAttachments = new PipelineColorBlendAttachmentState[activeColorFormats.Count];
        ColorComponentFlags mask = (colorMask[0] ? ColorComponentFlags.RBit : 0)
            | (colorMask[1] ? ColorComponentFlags.GBit : 0)
            | (colorMask[2] ? ColorComponentFlags.BBit : 0)
            | (colorMask[3] ? ColorComponentFlags.ABit : 0);
        for (int i = 0; i < activeColorFormats.Count; i++) {
            blendAttachments[i] = new() {
                BlendEnable = blend,
                SrcColorBlendFactor = blend ? MapBlend(blendSrc) : BlendFactor.One,
                DstColorBlendFactor = blend ? MapBlend(blendDst) : BlendFactor.Zero,
                ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = blend ? MapBlend(blendSrc) : BlendFactor.One,
                DstAlphaBlendFactor = blend ? MapBlend(blendDst) : BlendFactor.Zero,
                AlphaBlendOp = BlendOp.Add,
                ColorWriteMask = mask,
            };
        }
        PipelineColorBlendStateCreateInfo colorBlend = new() {
            SType = StructureType.PipelineColorBlendStateCreateInfo,
            AttachmentCount = (uint)activeColorFormats.Count,
        };
        DynamicState[] dynamic = { DynamicState.Viewport, DynamicState.Scissor, DynamicState.DepthBias };
        PipelineDynamicStateCreateInfo dynamicState = new() {
            SType = StructureType.PipelineDynamicStateCreateInfo,
            DynamicStateCount = (uint)dynamic.Length,
        };

        VertexInputBindingDescription[] bindingArr = bindings.ToArray();
        VertexInputAttributeDescription[] attrArr = attributes.ToArray();
        PipelineShaderStageCreateInfo[] stageArr = stages.ToArray();
        Format[] formats = activeColorFormats.ToArray();
        fixed (VertexInputBindingDescription* pBindings = bindingArr)
        fixed (VertexInputAttributeDescription* pAttrs = attrArr)
        fixed (PipelineShaderStageCreateInfo* pStages = stageArr)
        fixed (PipelineColorBlendAttachmentState* pBlend = blendAttachments)
        fixed (DynamicState* pDynamic = dynamic)
        fixed (Format* pFormats = formats) {
            vertexInput.VertexBindingDescriptionCount = (uint)bindingArr.Length;
            vertexInput.PVertexBindingDescriptions = pBindings;
            vertexInput.VertexAttributeDescriptionCount = (uint)attrArr.Length;
            vertexInput.PVertexAttributeDescriptions = pAttrs;
            colorBlend.PAttachments = pBlend;
            dynamicState.PDynamicStates = pDynamic;
            PipelineRenderingCreateInfo rendering = new() {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = (uint)formats.Length,
                PColorAttachmentFormats = pFormats,
                DepthAttachmentFormat = activeDepthFormat,
                StencilAttachmentFormat = Format.Undefined,
            };
            /// GL clip space keeps z in [-1,1]; without this every draw loses the near half
            /// of its NDC depth range (hemispheres, clipped ground) and the shadow pass writes
            /// depths over a different range than the shaders' *0.5+0.5 projection assumes.
            /// The struct belongs in the viewport state's pNext chain — any other chain is
            /// ignored by drivers.
            PipelineViewportDepthClipControlCreateInfoEXT depthClip = new() {
                SType = StructureType.PipelineViewportDepthClipControlCreateInfoExt,
                NegativeOneToOne = depthClipControlEnabled,
            };
            if (depthClipControlEnabled) viewportState.PNext = &depthClip;
            GraphicsPipelineCreateInfo ci = new() {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &rendering,
                StageCount = (uint)stageArr.Length,
                PStages = pStages,
                PVertexInputState = &vertexInput,
                PInputAssemblyState = &inputAssembly,
                PViewportState = &viewportState,
                PRasterizationState = &raster,
                PMultisampleState = &multisample,
                PDepthStencilState = &depthState,
                PColorBlendState = &colorBlend,
                PDynamicState = &dynamicState,
                Layout = p.Layout,
            };
            Pipeline pipeline;
            Result r = vk.CreateGraphicsPipelines(device, default, 1, &ci, null, &pipeline);
            if (r != Result.Success) throw new Exception($"[Vulkan] pipeline creation failed: {r} ({key})");
            return pipeline;
        }
    }

    static CompareOp MapDepthFunc (DepthFunction f) => f switch {
        DepthFunction.Never => CompareOp.Never,
        DepthFunction.Less => CompareOp.Less,
        DepthFunction.Equal => CompareOp.Equal,
        DepthFunction.Lequal => CompareOp.LessOrEqual,
        DepthFunction.Greater => CompareOp.Greater,
        DepthFunction.Notequal => CompareOp.NotEqual,
        DepthFunction.Gequal => CompareOp.GreaterOrEqual,
        DepthFunction.Always => CompareOp.Always,
        _ => CompareOp.LessOrEqual,
    };

    static BlendFactor MapBlend (BlendingFactor f) => f switch {
        BlendingFactor.Zero => BlendFactor.Zero,
        BlendingFactor.One => BlendFactor.One,
        BlendingFactor.SrcColor => BlendFactor.SrcColor,
        BlendingFactor.OneMinusSrcColor => BlendFactor.OneMinusSrcColor,
        BlendingFactor.SrcAlpha => BlendFactor.SrcAlpha,
        BlendingFactor.OneMinusSrcAlpha => BlendFactor.OneMinusSrcAlpha,
        BlendingFactor.DstAlpha => BlendFactor.DstAlpha,
        BlendingFactor.OneMinusDstAlpha => BlendFactor.OneMinusDstAlpha,
        BlendingFactor.DstColor => BlendFactor.DstColor,
        BlendingFactor.OneMinusDstColor => BlendFactor.OneMinusDstColor,
        BlendingFactor.SrcAlphaSaturate => BlendFactor.SrcAlphaSaturate,
        _ => BlendFactor.One,
    };

    // ------------------------------------------------------------ descriptors

    void BindDescriptors (Prog p, CommandBuffer cb) {
        if (!p.HasSetLayout) return;
        Buffer ubo = default;
        ulong uboOffset = 0;
        if (p.HasUbo && p.Size > 0) {
            (Buffer buf, ulong off) = ArenaAlloc(uniformArena, (ulong)p.Size, (ulong)minUniformOffsetAlignment, "ubo");
            ubo = buf;
            uboOffset = off;
            if (p.Data.Length > 0) {
                fixed (byte* src = p.Data) {
                    System.Buffer.MemoryCopy(src, uniformArena.Mapped + off, p.Size, Math.Min(p.Size, p.Data.Length));
                }
            }
        }

        StringBuilder keyBuilder = new();
        keyBuilder.Append(p.Id).Append('|').Append(ubo.Handle).Append('|').Append(p.Size).Append('|');
        List<(string name, Member member, Tex tex, ImageView view, Sampler sampler)> samplers = new();
        foreach (Member member in p.Active) {
            if (!member.Sampler) continue;
            int unit = p.SamplerUnits.TryGetValue(member.Binding, out int u) ? u : 0;
            uint texId = unit >= 0 && unit < unitTextures.Length ? unitTextures[unit] : 0;
            Tex tex = texId != 0 && textures.TryGetValue(texId, out Tex? found) && found.Img.Handle != 0 ? found : fallbackTexture;
            ImageView view = SampleView(tex, member.GlslType);
            Sampler sampler = GetSampler(tex);
            keyBuilder.Append(member.Binding).Append(':').Append(view.Handle).Append(':').Append(sampler.Handle).Append(';');
            samplers.Add((member.Name, member, tex, view, sampler));
        }
        string key = keyBuilder.ToString();
        if (!descriptorCache.TryGetValue(key, out DescriptorSet set)) {
            DescriptorSetLayout layout = p.SetLayout;
            DescriptorSetAllocateInfo alloc = new() {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = descriptorPool,
                DescriptorSetCount = 1,
                PSetLayouts = &layout,
            };
            Result ar = vk.AllocateDescriptorSets(device, in alloc, out set);
            if (ar != Result.Success) throw new Exception($"[Vulkan] descriptor set allocation failed: {ar}");

            DescriptorBufferInfo bufferInfo = default;
            bool hasBufferWrite = p.HasUbo && p.Size > 0;
            if (hasBufferWrite) bufferInfo = new DescriptorBufferInfo { Buffer = ubo, Offset = 0, Range = (ulong)p.Size };

            DescriptorImageInfo[] infoArr = new DescriptorImageInfo[samplers.Count];
            for (int i = 0; i < samplers.Count; i++)
                infoArr[i] = new DescriptorImageInfo { Sampler = samplers[i].sampler, ImageView = samplers[i].view, ImageLayout = ImageLayout.General };

            WriteDescriptorSet[] writeArr = new WriteDescriptorSet[(hasBufferWrite ? 1 : 0) + samplers.Count];
            int wi = 0;
            if (hasBufferWrite) {
                writeArr[wi++] = new WriteDescriptorSet {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = set,
                    DstBinding = 0,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.UniformBufferDynamic,
                };
            }
            for (int i = 0; i < samplers.Count; i++) {
                writeArr[wi++] = new WriteDescriptorSet {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = set,
                    DstBinding = (uint)samplers[i].member.Binding,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.CombinedImageSampler,
                };
            }
            DescriptorBufferInfo* pBuffer = &bufferInfo;
            fixed (DescriptorImageInfo* pInfo = infoArr)
            fixed (WriteDescriptorSet* pWrites = writeArr) {
                if (hasBufferWrite) pWrites[0].PBufferInfo = pBuffer;
                for (int i = 0; i < samplers.Count; i++) pWrites[(hasBufferWrite ? 1 : 0) + i].PImageInfo = pInfo + i;
                if (writeArr.Length > 0) vk.UpdateDescriptorSets(device, (uint)writeArr.Length, pWrites, 0, null);
            }
            descriptorCache[key] = set;
        }

        if (p.HasUbo && p.Size > 0) {
            uint offset = (uint)uboOffset;
            vk.CmdBindDescriptorSets(cb, PipelineBindPoint.Graphics, p.Layout, 0, 1, &set, 1, &offset);
        } else {
            vk.CmdBindDescriptorSets(cb, PipelineBindPoint.Graphics, p.Layout, 0, 1, &set, 0, null);
        }
    }

    Sampler GetSampler (Tex t) {
        string key = $"{t.MinFilter},{t.MagFilter},{t.WrapS},{t.WrapT},{t.MinLod},{t.MaxLod},{t.CompareMode},{t.CompareFunc}";
        if (t.Sampler.Handle != 0 && t.SamplerKey == key) return t.Sampler;
        (Filter min, SamplerMipmapMode mip) = t.MinFilter switch {
            0x2600 => (Filter.Nearest, SamplerMipmapMode.Nearest),
            0x2601 => (Filter.Linear, SamplerMipmapMode.Nearest),
            0x2700 => (Filter.Nearest, SamplerMipmapMode.Nearest),
            0x2701 => (Filter.Nearest, SamplerMipmapMode.Linear),
            0x2702 => (Filter.Linear, SamplerMipmapMode.Nearest),
            _ => (Filter.Linear, SamplerMipmapMode.Linear),
        };
        Filter mag = t.MagFilter == 0x2601 ? Filter.Linear : Filter.Nearest;
        float maxLod = Math.Min(t.MaxLod, t.Levels - 1);
        if (maxLod < 0) maxLod = 0;
        float minLod = Math.Max(0, t.MinLod);
        SamplerAddressMode wrapS = MapWrap(t.WrapS), wrapT = MapWrap(t.WrapT);
        SamplerCreateInfo ci = new() {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = mag,
            MinFilter = min,
            MipmapMode = mip,
            AddressModeU = wrapS,
            AddressModeV = wrapT,
            AddressModeW = SamplerAddressMode.Repeat,
            MipLodBias = 0,
            AnisotropyEnable = false,
            MaxAnisotropy = 1,
            CompareEnable = t.CompareMode == 0x884E && t.IsDepth,
            CompareOp = MapCompareFunc(t.CompareFunc),
            MinLod = minLod,
            MaxLod = maxLod,
            BorderColor = t.WrapS == 0x812D ? BorderColor.FloatTransparentBlack : BorderColor.FloatTransparentBlack,
            UnnormalizedCoordinates = false,
        };
        Sampler sampler;
        vk.CreateSampler(device, in ci, null, out sampler);
        if (t.Sampler.Handle != 0) {
            Sampler old = t.Sampler;
            deferred.Add(() => vk.DestroySampler(device, old, null));
        }
        t.Sampler = sampler;
        t.SamplerKey = key;
        return sampler;
    }

    static SamplerAddressMode MapWrap (uint wrap) => wrap switch {
        0x8370 => SamplerAddressMode.MirroredRepeat,
        0x812F => SamplerAddressMode.ClampToEdge,
        0x812D => SamplerAddressMode.ClampToBorder,
        _ => SamplerAddressMode.Repeat,
    };

    static CompareOp MapCompareFunc (uint func) => func switch {
        0x0200 => CompareOp.Never,
        0x0201 => CompareOp.Less,
        0x0202 => CompareOp.Equal,
        0x0203 => CompareOp.LessOrEqual,
        0x0204 => CompareOp.Greater,
        0x0205 => CompareOp.NotEqual,
        0x0206 => CompareOp.GreaterOrEqual,
        0x0207 => CompareOp.Always,
        _ => CompareOp.LessOrEqual,
    };

    // ------------------------------------------------------------ GLSL -> SPIR-V

    sealed class UniDecl {
        public string Type = "";
        public string Name = "";
        public string Dim = "";
        public int Count = 1;
        public bool Sampler;
        /// GLSL default initializer text (`uniform float x = 1.0;`), "" when absent.
        /// GL starts such uniforms at the default; SPIR-V drops the initializer, so the
        /// CPU mirror has to be seeded from it after linking.
        public string Init = "";
    }

    static readonly Regex UniformRx = new(
        @"^[ \t]*uniform[ \t]+(?:(?:highp|mediump|lowp)[ \t]+)?([A-Za-z_][A-Za-z0-9_]*)[ \t]+([A-Za-z_][A-Za-z0-9_]*)[ \t]*(\[[^\]]*\])?[ \t]*(?:=([^;]*))?;[ \t]*(?://[^\n]*)?\r?$",
        RegexOptions.Multiline | RegexOptions.Compiled);
    static readonly Regex DefineRx = new(
        @"^[ \t]*#define[ \t]+([A-Za-z_][A-Za-z0-9_]*)[ \t]+([0-9]+)[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.Compiled);
    static readonly Regex VersionRx = new(@"^[ \t]*#version[^\n]*", RegexOptions.Multiline | RegexOptions.Compiled);

    static int AlignUp (int v, int a) => (v + a - 1) / a * a;

    static bool IsSamplerType (string type) => type.StartsWith("sampler", StringComparison.Ordinal);

    static UniformType SamplerUniformType (string type) => type switch {
        "samplerCube" => UniformType.SamplerCube,
        "sampler2DShadow" => UniformType.Sampler2DShadow,
        "samplerCubeShadow" => UniformType.SamplerCubeShadow,
        "sampler2DArray" => UniformType.Sampler2DArray,
        "sampler2DArrayShadow" => UniformType.Sampler2DArrayShadow,
        "samplerCubeArray" => UniformType.SamplerCubeMapArray,
        "samplerCubeArrayShadow" => UniformType.SamplerCubeMapArrayShadow,
        "sampler1D" => UniformType.Sampler1D,
        "sampler3D" => UniformType.Sampler3D,
        _ => UniformType.Sampler2D,
    };

    static bool UniformInfo (string type, out int elemSize, out int align, out UniformType u) {
        elemSize = 4; align = 4; u = UniformType.Float;
        switch (type) {
        case "float": return true;
        case "int": u = UniformType.Int; return true;
        case "uint": u = UniformType.UnsignedInt; return true;
        case "bool": u = UniformType.Bool; return true;
        case "vec2": elemSize = 8; align = 8; u = UniformType.FloatVec2; return true;
        case "vec3": elemSize = 12; align = 16; u = UniformType.FloatVec3; return true;
        case "vec4": elemSize = 16; align = 16; u = UniformType.FloatVec4; return true;
        case "ivec2": elemSize = 8; align = 8; u = UniformType.IntVec2; return true;
        case "ivec3": elemSize = 12; align = 16; u = UniformType.IntVec3; return true;
        case "ivec4": elemSize = 16; align = 16; u = UniformType.IntVec4; return true;
        case "uvec2": elemSize = 8; align = 8; u = UniformType.UnsignedIntVec2; return true;
        case "uvec3": elemSize = 12; align = 16; u = UniformType.UnsignedIntVec3; return true;
        case "uvec4": elemSize = 16; align = 16; u = UniformType.UnsignedIntVec4; return true;
        case "bvec2": elemSize = 8; align = 8; u = UniformType.BoolVec2; return true;
        case "bvec3": elemSize = 12; align = 16; u = UniformType.BoolVec3; return true;
        case "bvec4": elemSize = 16; align = 16; u = UniformType.BoolVec4; return true;
        case "mat2": elemSize = 32; align = 16; u = UniformType.FloatMat2; return true;
        case "mat3": elemSize = 48; align = 16; u = UniformType.FloatMat3; return true;
        case "mat4": elemSize = 64; align = 16; u = UniformType.FloatMat4; return true;
        case "mat2x3": elemSize = 32; align = 16; u = UniformType.FloatMat2x3; return true;
        case "mat2x4": elemSize = 32; align = 16; u = UniformType.FloatMat2x4; return true;
        case "mat3x2": elemSize = 48; align = 16; u = UniformType.FloatMat3x2; return true;
        case "mat3x4": elemSize = 48; align = 16; u = UniformType.FloatMat3x4; return true;
        case "mat4x2": elemSize = 64; align = 16; u = UniformType.FloatMat4x2; return true;
        case "mat4x3": elemSize = 64; align = 16; u = UniformType.FloatMat4x3; return true;
        default: return false;
        }
    }

    static Dictionary<string, string> ScanDefines (string src) {
        Dictionary<string, string> defines = new();
        foreach (Match m in DefineRx.Matches(src)) defines[m.Groups[1].Value] = m.Groups[2].Value;
        return defines;
    }

    static List<UniDecl> ScanUniforms (string src, Dictionary<string, string> defines) {
        List<UniDecl> list = new();
        foreach (Match m in UniformRx.Matches(src)) {
            string type = m.Groups[1].Value;
            string name = m.Groups[2].Value;
            string dim = m.Groups[3].Value;
            UniDecl d = new() { Type = type, Name = name, Dim = dim, Sampler = IsSamplerType(type) };
            if (m.Groups[4].Success) d.Init = m.Groups[4].Value.Trim();
            if (dim.Length > 2) {
                string inner = dim[1..^1].Trim();
                if (int.TryParse(inner, out int n)) d.Count = Math.Max(1, n);
                else if (defines.TryGetValue(inner, out string? v) && int.TryParse(v, out int n2)) d.Count = Math.Max(1, n2);
            }
            list.Add(d);
        }
        return list;
    }

    /// <summary>
    /// Seeds the CPU uniform mirror with the defaults declared in GLSL (`uniform float x = 1.0;`).
    /// GL applies those defaults until the uniform is set; Vulkan/SPIR-V has no such concept,
    /// so a shader relying on one (e.g. uFireflyClamp = 1.0) would otherwise see zero.
    /// Only literal and constructor initializers are handled; anything else is left at zero.
    /// </summary>
    static void ApplyUniformDefaults (Prog p, List<UniDecl> union) {
        foreach (UniDecl d in union) {
            if (d.Init.Length == 0 || d.Count > 1 || d.Type.StartsWith("mat", StringComparison.Ordinal)) continue;
            if (!p.Members.TryGetValue(d.Name, out Member? m)) continue;
            if (!TryParseGlslConstant(d.Init, out double[] values)) continue;

            bool ints = m.Type is UniformType.Int or UniformType.UnsignedInt or UniformType.Bool
                or UniformType.IntVec2 or UniformType.IntVec3 or UniformType.IntVec4
                or UniformType.UnsignedIntVec2 or UniformType.UnsignedIntVec3 or UniformType.UnsignedIntVec4
                or UniformType.BoolVec2 or UniformType.BoolVec3 or UniformType.BoolVec4;
            int components = Math.Min(values.Length, m.ElemSize / 4);
            for (int i = 0; i < components; i++) {
                int at = m.Offset + i * 4;
                if (at < 0 || at + 4 > p.Data.Length) break;
                if (ints) BitConverter.TryWriteBytes(new Span<byte>(p.Data, at, 4), (int)values[i]);
                else BitConverter.TryWriteBytes(new Span<byte>(p.Data, at, 4), (float)values[i]);
            }
        }
    }

    static readonly Regex CtorRx = new(@"^(?:vec|ivec|uvec|bvec)([234]?)\s*\((.*)\)$", RegexOptions.Compiled);
    static readonly Regex NumberRx = new(@"^[+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$", RegexOptions.Compiled);

    static bool TryParseGlslConstant (string expr, out double[] values) {
        values = [];
        string t = expr.Trim();
        if (t is "true" or "false") { values = [t == "true" ? 1.0 : 0.0]; return true; }

        Match ctor = CtorRx.Match(t);
        if (ctor.Success) {
            int n = ctor.Groups[1].Success ? ctor.Groups[1].Value[0] - '0' : 1;
            string[] args = ctor.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            List<double> parsed = new();
            foreach (string arg in args) {
                if (!double.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)) return false;
                parsed.Add(v);
            }
            if (parsed.Count == 1) { values = new double[n]; Array.Fill(values, parsed[0]); return true; }
            if (parsed.Count != n) return false;
            values = parsed.ToArray();
            return true;
        }

        if (NumberRx.IsMatch(t) &&
            double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double single)) {
            values = [single];
            return true;
        }
        return false;
    }

    static string BuildBlock (List<UniDecl> members) {        StringBuilder sb = new();
        sb.Append("layout(set = 0, binding = 0, std140) uniform _VkUBlock {\n");
        if (members.Count == 0) sb.Append("    vec4 _vkPad;\n");
        foreach (UniDecl d in members) {
            sb.Append("    ").Append(d.Type).Append(' ').Append(d.Name);
            if (d.Count > 1) sb.Append('[').Append(d.Count).Append(']');
            sb.Append(";\n");
        }
        sb.Append("} _VkUniforms;\n");
        return sb.ToString();
    }

    static string InsertBlock (string src, string block) {
        string[] lines = src.Split('\n');
        int insertAt = 0;
        bool inComment = false;
        for (int i = 0; i < lines.Length; i++) {
            string t = lines[i].Trim();
            if (inComment) {
                if (t.Contains("*/")) inComment = false;
                insertAt = i + 1;
                continue;
            }
            if (t.Length == 0 || t.StartsWith("//")) { insertAt = i + 1; continue; }
            if (t.StartsWith("/*")) {
                if (!t.Contains("*/")) inComment = true;
                insertAt = i + 1;
                continue;
            }
            if (t.StartsWith("#")) { insertAt = i + 1; continue; }
            break;
        }
        List<string> outLines = new(lines);
        outLines.Insert(insertAt, block);
        return string.Join('\n', outLines);
    }

    string TransformStage (string source, List<UniDecl> stageDecls, string block,
        Dictionary<string, int> samplerBindings) {
        source = source.Replace("\r\n", "\n").TrimStart('﻿').TrimEnd();
        source = VersionRx.Replace(source, "#version 450");

        // remove non-sampler declarations, give samplers an explicit set/binding
        source = UniformRx.Replace(source, m => {
            string type = m.Groups[1].Value;
            string name = m.Groups[2].Value;
            if (!IsSamplerType(type)) return string.Empty;
            int binding = samplerBindings.TryGetValue(name, out int b) ? b : 1;
            string dim = m.Groups[3].Value;
            return $"layout(set = 0, binding = {binding}) uniform {type} {name}{dim};";
        });

        // prefix this stage's block member references
        foreach (UniDecl d in stageDecls) {
            if (d.Sampler) continue;
            source = Regex.Replace(source, $@"(?<![.\w]){d.Name}\b", "_VkUniforms." + d.Name);
        }

        source = InsertBlock(source, block);
        source = Regex.Replace(source, @"\bgl_VertexID\b", "gl_VertexIndex");
        source = Regex.Replace(source, @"\bgl_InstanceID\b", "gl_InstanceIndex");
        return source;
    }

    void LinkProgramCore (Prog p, string vertexSource, string fragmentSource) {
        Dictionary<string, string> defines = ScanDefines(fragmentSource);
        foreach (var kv in ScanDefines(vertexSource)) defines[kv.Key] = kv.Value;

        List<UniDecl> vDecls = ScanUniforms(vertexSource, defines);
        List<UniDecl> fDecls = ScanUniforms(fragmentSource, defines);

        List<UniDecl> union = new();
        Dictionary<string, UniDecl> unionByName = new();
        foreach (UniDecl d in vDecls.Concat(fDecls)) {
            if (d.Sampler || unionByName.ContainsKey(d.Name)) continue;
            unionByName[d.Name] = d;
            union.Add(d);
        }

        Dictionary<string, int> samplerBindings = new();
        Dictionary<string, string> samplerTypes = new();
        List<string> samplerOrder = new();
        int nextBinding = 1;
        foreach (UniDecl d in vDecls.Concat(fDecls)) {
            if (!d.Sampler || samplerBindings.ContainsKey(d.Name)) continue;
            samplerBindings[d.Name] = nextBinding++;
            samplerTypes[d.Name] = d.Type;
            samplerOrder.Add(d.Name);
        }

        string block = BuildBlock(union);
        string vSrc = TransformStage(vertexSource, vDecls, block, samplerBindings);
        string fSrc = TransformStage(fragmentSource, fDecls, block, samplerBindings);

        byte[] vSpv = CompileSpirv(vSrc, ShaderKind.GlslVertexShader, $"prog{p.Id}.vert", out string vErr);
        if (vSpv.Length == 0) {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, $"vkfail{p.Id}.vert"), vSrc);
            throw new Exception("vertex: " + vErr);
        }
        byte[] fSpv = CompileSpirv(fSrc, ShaderKind.GlslFragmentShader, $"prog{p.Id}.frag", out string fErr);
        if (fSpv.Length == 0) {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, $"vkfail{p.Id}.frag"), fSrc);
            throw new Exception("fragment: " + fErr);
        }

        foreach (ShaderModule old in p.Modules) deferred.Add(() => vk.DestroyShaderModule(device, old, null));
        p.Modules.Clear();
        p.Modules.Add(ModuleFromSpv(vSpv));
        p.Modules.Add(ModuleFromSpv(fSpv));

        p.Members.Clear();
        p.Active.Clear();
        p.Samplers.Clear();
        p.SamplerUnits.Clear();

        int offset = 0;
        foreach (UniDecl d in union) {
            if (!UniformInfo(d.Type, out int elem, out int align, out UniformType u))
                throw new Exception($"unsupported uniform type '{d.Type}' ({d.Name})");
            // std140: array start is rounded up to a vec4 boundary
            int memberAlign = d.Count > 1 ? Math.Max(align, 16) : align;
            offset = AlignUp(offset, memberAlign);
            Member m = new() {
                Name = d.Name,
                GlslType = d.Type,
                Offset = offset,
                ElemSize = elem,
                Stride = AlignUp(elem, 16),
                Count = d.Count,
                Type = u,
            };
            offset += m.Count > 1 ? m.Stride * m.Count : elem;
            p.Members[d.Name] = m;
            p.Active.Add(m);
        }
        p.Size = AlignUp(offset, 16);
        p.HasUbo = union.Count > 0;
        p.Data = p.HasUbo ? new byte[p.Size] : Array.Empty<byte>();
        if (p.HasUbo) ApplyUniformDefaults(p, union);

        foreach (string name in samplerOrder) {
            Member m = new() {
                Name = name,
                GlslType = samplerTypes[name],
                Sampler = true,
                Binding = samplerBindings[name],
                Count = 1,
                Type = SamplerUniformType(samplerTypes[name]),
            };
            p.Samplers[name] = m;
            p.Active.Add(m);
        }

        if (p.HasSetLayout) {
            DescriptorSetLayout oldLayout = p.SetLayout;
            PipelineLayout oldPipelineLayout = p.Layout;
            deferred.Add(() => {
                vk.DestroyDescriptorSetLayout(device, oldLayout, null);
                vk.DestroyPipelineLayout(device, oldPipelineLayout, null);
            });
        }

        List<DescriptorSetLayoutBinding> layoutBindings = new();
        if (p.HasUbo) {
            layoutBindings.Add(new DescriptorSetLayoutBinding {
                Binding = 0,
                DescriptorType = DescriptorType.UniformBufferDynamic,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            });
        }
        foreach (string name in samplerOrder) {
            layoutBindings.Add(new DescriptorSetLayoutBinding {
                Binding = (uint)samplerBindings[name],
                DescriptorType = DescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            });
        }
        DescriptorSetLayoutBinding[] bindingArr = layoutBindings.ToArray();
        DescriptorSetLayout setLayout;
        fixed (DescriptorSetLayoutBinding* pB = bindingArr) {
            DescriptorSetLayoutCreateInfo ci = new() {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = (uint)bindingArr.Length,
                PBindings = bindingArr.Length > 0 ? pB : null,
            };
            vk.CreateDescriptorSetLayout(device, in ci, null, out setLayout);
        }
        PipelineLayoutCreateInfo plc = new() {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
        };
        PipelineLayout layout;
        vk.CreatePipelineLayout(device, in plc, null, out layout);
        p.SetLayout = setLayout;
        p.Layout = layout;
        p.HasSetLayout = true;
    }

    ShaderModule ModuleFromSpv (byte[] spv) {
        fixed (byte* p = spv) {
            ShaderModuleCreateInfo ci = new() {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spv.Length,
                PCode = (uint*)p,
            };
            vk.CreateShaderModule(device, in ci, null, out ShaderModule module);
            return module;
        }
    }

    // ------------------------------------------------------------ shader objects

    public override uint CreateShader (ShaderType type) {
        uint id = nextShader++;
        shaders[id] = new ShaderObj { Id = id, Type = type };
        return id;
    }

    public override void ShaderSource (uint shader, string source) {
        if (shaders.TryGetValue(shader, out ShaderObj? s)) s.Source = source;
    }

    public override void CompileShader (uint shader) { }

    public override void GetShader (uint shader, ShaderParameterName pname, out int param) {
        param = pname == ShaderParameterName.CompileStatus ? 1 : 0;
    }

    public override string GetShaderInfoLog (uint shader) => string.Empty;

    public override void DeleteShader (uint shader) => shaders.Remove(shader);

    public override uint CreateProgram () {
        uint id = nextProgram++;
        programs[id] = new Prog { Id = id };
        return id;
    }

    public override void AttachShader (uint program, uint shader) {
        if (!programs.TryGetValue(program, out Prog? p)) return;
        if (!shaders.TryGetValue(shader, out ShaderObj? s)) return;
        p.Sources[s.Type] = s.Source;
    }

    public override void DetachShader (uint program, uint shader) { }

    public override void LinkProgram (uint program) {
        if (!programs.TryGetValue(program, out Prog? p)) return;
        if (!p.Sources.TryGetValue(ShaderType.VertexShader, out string? vertex) ||
            !p.Sources.TryGetValue(ShaderType.FragmentShader, out string? fragment)) {
            p.Linked = 0;
            p.Log = "missing vertex or fragment source";
            Log.log($"[Vulkan] program {p.Id} link: {p.Log}", LogType.warning);
            return;
        }
        try {
            EnsureBlitInfrastructure();
            LinkProgramCore(p, vertex, fragment);
            p.Linked = 1;
        } catch (Exception ex) {
            p.Linked = 0;
            p.Log = ex.Message;
            Log.log($"[Vulkan] program {p.Id} failed: {ex.Message}", LogType.warning);
        }
    }

    public override void GetProgram (uint program, ProgramPropertyARB pname, out int param) {
        param = 0;
        if (!programs.TryGetValue(program, out Prog? p)) return;
        if (pname == ProgramPropertyARB.LinkStatus) param = p.Linked;
        else if (pname == ProgramPropertyARB.ActiveUniformBlocks) param = 0;
    }

    public override void GetProgram (uint program, GLEnum pname, out int param) {
        param = 0;
        if (!programs.TryGetValue(program, out Prog? p)) return;
        if (pname == GLEnum.ActiveUniforms) param = p.Active.Count;
        else if (pname == GLEnum.LinkStatus) param = p.Linked;
    }

    public override string GetProgramInfoLog (uint program) => programs.TryGetValue(program, out Prog? p) ? p.Log : string.Empty;

    public override void DeleteProgram (uint program) {
        if (!programs.TryGetValue(program, out Prog? p)) return;
        programs.Remove(program);
        if (currentProgram == program) currentProgram = 0;
        deferred.Add(() => {
            foreach (ShaderModule m in p.Modules) vk.DestroyShaderModule(device, m, null);
            if (p.HasSetLayout) vk.DestroyDescriptorSetLayout(device, p.SetLayout, null);
            if (p.Layout.Handle != 0) vk.DestroyPipelineLayout(device, p.Layout, null);
        });
    }

    public override void UseProgram (uint program) => currentProgram = program;

    // ------------------------------------------------------------ reflection

    public override string GetActiveUniform (uint program, uint index, out int size, out UniformType type) {
        size = 0;
        type = UniformType.Float;
        if (!programs.TryGetValue(program, out Prog? p) || index >= p.Active.Count) return string.Empty;
        Member m = p.Active[(int)index];
        size = m.Count;
        type = m.Type;
        return m.Count > 1 ? $"{m.Name}[0]" : m.Name;
    }

    public override void GetActiveUniforms (uint program, uint uniformCount, uint* uniformIndices, GLEnum pname, int* parameters) {
        for (uint i = 0; i < uniformCount; i++) {
            if (pname == GLEnum.UniformBlockIndex) parameters[i] = -1;
            else parameters[i] = 0;
        }
    }

    public override int GetUniformLocation (uint program, string name) {
        if (!programs.TryGetValue(program, out Prog? p)) return -1;
        string baseName = name.Contains('[') ? name[..name.IndexOf('[')] : name;
        if (p.Members.TryGetValue(baseName, out Member? m)) return m.Offset;
        if (p.Samplers.TryGetValue(baseName, out Member? s)) return -(s.Binding + 2);
        return -1;
    }

    // ------------------------------------------------------------ uniforms

    Member? UniformMember (int location, out Prog? program) {
        program = null;
        if (location < 0) return null;
        if (!programs.TryGetValue(currentProgram, out Prog? p)) return null;
        program = p;
        foreach (Member m in p.Active) {
            if (!m.Sampler && m.Offset == location) return m;
        }
        return null;
    }

    void WriteBytes (Prog p, Member m, int offsetInMember, void* src, int bytes) {
        int at = m.Offset + offsetInMember;
        if (at < 0 || at + bytes > p.Data.Length) return;
        Marshal.Copy((IntPtr)src, p.Data, at, bytes);
    }

    static void WriteFloats (byte[] data, int at, float* values, int count) {
        for (int i = 0; i < count; i++) {
            int o = at + i * 4;
            if (o + 4 > data.Length) return;
            BitConverter.TryWriteBytes(new Span<byte>(data, o, 4), values[i]);
        }
    }

    public override void Uniform1 (int location, int v0) {
        if (location <= -2) {
            int binding = -location - 2;
            if (programs.TryGetValue(currentProgram, out Prog? p2)) p2.SamplerUnits[binding] = v0;
            return;
        }
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        if (m.Offset + 4 <= p.Data.Length) BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset, 4), v0);
    }

    public override void Uniform1 (int location, float v0) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        if (m.Offset + 4 <= p.Data.Length) BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset, 4), v0);
    }

    public override void Uniform1 (int location, uint count, float[] value) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        int n = (int)Math.Min(count, (uint)m.Count);
        for (int i = 0; i < n && i < value.Length; i++) {
            int at = m.Offset + i * m.Stride;
            if (at + 4 <= p.Data.Length) BitConverter.TryWriteBytes(new Span<byte>(p.Data, at, 4), value[i]);
        }
    }

    public override void Uniform1 (int location, uint count, int[] value) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        int n = (int)Math.Min(count, (uint)m.Count);
        for (int i = 0; i < n && i < value.Length; i++) {
            int at = m.Offset + i * m.Stride;
            if (at + 4 <= p.Data.Length) BitConverter.TryWriteBytes(new Span<byte>(p.Data, at, 4), value[i]);
        }
    }

    public override void Uniform2 (int location, float v0, float v1) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        if (m.Offset + 8 <= p.Data.Length) {
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset, 4), v0);
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset + 4, 4), v1);
        }
    }

    public override void Uniform3 (int location, float v0, float v1, float v2) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        if (m.Offset + 12 <= p.Data.Length) {
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset, 4), v0);
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset + 4, 4), v1);
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset + 8, 4), v2);
        }
    }

    public override void Uniform3 (int location, uint count, ref float value) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        int n = (int)Math.Min(count, (uint)m.Count);
        fixed (float* src = &value) {
            for (int i = 0; i < n; i++) {
                int at = m.Offset + i * m.Stride;
                if (at + 12 > p.Data.Length) break;
                WriteFloats(p.Data, at, src + i * 3, 3);
            }
        }
    }

    public override void Uniform4 (int location, float v0, float v1, float v2, float v3) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        if (m.Offset + 16 <= p.Data.Length) {
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset, 4), v0);
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset + 4, 4), v1);
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset + 8, 4), v2);
            BitConverter.TryWriteBytes(new Span<byte>(p.Data, m.Offset + 12, 4), v3);
        }
    }

    public override void UniformMatrix4 (int location, uint count, bool transpose, float* value) {
        Member? m = UniformMember(location, out Prog? p);
        if (m is null || p is null) return;
        int n = (int)Math.Min(count, (uint)m.Count);
        int elem = Math.Min(64, m.ElemSize);
        for (int i = 0; i < n; i++) {
            int at = m.Offset + i * m.Stride;
            if (at + elem > p.Data.Length) break;
            fixed (byte* dst = p.Data) System.Buffer.MemoryCopy(value + i * 64, dst + at, elem, elem);
        }
    }
}
