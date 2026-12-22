using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Semaphore = Silk.NET.Vulkan.Semaphore;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;

namespace TileRidge.Vulkan;

/// <summary>
/// The smallest Vulkan setup that can hand a rendered image to someone else's compositor:
/// an instance, a device chosen to match that compositor's GPU, and the two Win32 external
/// handle extensions that let memory and semaphores cross the process's own boundary.
/// </summary>
public sealed unsafe class VulkanContext : IDisposable
{
    public readonly Vk Api = Vk.GetApi();
    public Instance Instance;
    public PhysicalDevice Physical;
    public Device Device;
    public Queue Queue;
    public uint QueueFamily;

    /// <summary>
    /// How many queues the graphics family offers. Asked rather than assumed: a second queue for
    /// transfers needs one, and plenty of drivers expose exactly one on this family.
    ///
    /// A transfer-only family is not an option here, because the mip chain is built with
    /// vkCmdBlitImage and blitting needs graphics.
    /// </summary>
    public uint QueueFamilyCount = 1;

    /// <summary>A second queue from the graphics family, for uploading off the drawing thread.</summary>
    public Queue TransferQueue;

    /// <summary>
    /// False where the family offers only one queue, which is common enough to have a fallback
    /// for: uploads then go inline on the drawing thread as they always did.
    /// </summary>
    public bool HasTransferQueue;
    public KhrExternalMemoryWin32 MemWin32 = null!;
    public KhrExternalSemaphoreWin32 SemWin32 = null!;
    public KhrPushDescriptor PushDescriptor = null!;
    public KhrAccelerationStructure? AccelerationStructure;
    public bool HasMemoryBudget;

    /// <summary>
    /// True when this device can trace rays from a shader.
    ///
    /// Optional at every level: the extensions are added only when present, the features only
    /// when the device reports them, and a device that has none is created exactly as before.
    /// Ray tracing is the one thing a card can do that OpenGL cannot reach at all, and also the
    /// one thing a different card may not have.
    /// </summary>
    /// <summary>
    /// True when validation was asked for but the layer is not installed.
    ///
    /// The tools go on without it and say so. Running unvalidated is worth saying out loud:
    /// invalid Vulkan can work perfectly on one driver and fail on another.
    /// </summary>
    public bool ValidationLayerMissing { get; private set; }

    /// <summary>Whether the loader can see a layer, asked before enabling it.</summary>
    private bool LayerIsInstalled(string name)
    {
        uint count = 0;
        if (Api.EnumerateInstanceLayerProperties(ref count, null) != Result.Success || count == 0) return false;
        var props = new LayerProperties[count];
        fixed (LayerProperties* p = props)
            if (Api.EnumerateInstanceLayerProperties(ref count, p) != Result.Success) return false;
        for (var i = 0; i < count; i++)
            fixed (LayerProperties* p = &props[i])
                if (SilkMarshal.PtrToString((nint)p->LayerName) == name) return true;
        return false;
    }

    public bool SupportsRayQuery;
    public bool SupportsAnisotropy;
    public float MaxAnisotropy = 1f;
    public int MaxSampleCount = 1;
    public float TimestampPeriodNs = 1f;

    /// <summary>Highest power-of-two sample count in a mask of supported counts.</summary>
    private static uint SampleCountOf(SampleCountFlags flags)
    {
        for (uint n = 64; n >= 1; n >>= 1)
            if ((flags & (SampleCountFlags)n) != 0) return n;
        return 1;
    }
    public string DeviceName = "";

    /// <summary>
    /// What kind of device this is, straight from <c>VkPhysicalDeviceProperties.deviceType</c>.
    ///
    /// The one backend that can answer this rather than reading a name: GL and WebGL have only a
    /// renderer string to go on.
    /// </summary>
    public TileRidge.Gl.GpuClass DeviceClass = TileRidge.Gl.GpuClass.Unknown;
    public byte[] DeviceUuid = new byte[16];

    /// <summary>Validation messages seen, by severity. Zero errors is the thing to assert.</summary>
    public int ValidationErrors, ValidationWarnings;
    public readonly List<string> ValidationMessages = new();
    private ExtDebugUtils? _debug;
    private DebugUtilsMessengerEXT _messenger;
    private DebugUtilsMessengerCallbackFunctionEXT? _callbackKeepAlive;

    public static VulkanContext Create(byte[]? wantUuid, byte[]? wantLuid, bool validate = false)
    {
        var c = new VulkanContext();
        c.Init(wantUuid, wantLuid, validate);
        return c;
    }

    private void Init(byte[]? wantUuid, byte[]? wantLuid, bool validate)
    {
        // ---- instance ----
        var appName = (byte*)SilkMarshal.StringToPtr("TileRidge Vulkan probe");
        var appInfo = new ApplicationInfo
        {
            SType = StructureType.ApplicationInfo,
            PApplicationName = appName,
            PEngineName = appName,
            ApiVersion = Vk.Version13,
        };
        // Needed to read a device's UUID/LUID so the right GPU can be picked, and to negotiate
        // external memory at all.
        var wanted = new List<string>
        {
            "VK_KHR_get_physical_device_properties2", "VK_KHR_external_memory_capabilities",
            "VK_KHR_external_semaphore_capabilities",
        };
        if (validate && LayerIsInstalled("VK_LAYER_KHRONOS_validation")) wanted.Add(ExtDebugUtils.ExtensionName);
        var instExt = wanted.ToArray();
        var instExtPtr = (byte**)SilkMarshal.StringArrayToPtr(instExt);

        // Enabled here rather than through VK_INSTANCE_LAYERS, which would also load the layer
        // into the host's own Vulkan instance and report its messages as ours.
        //
        // Asked for only if it is actually installed. vkCreateInstance fails outright on a layer
        // the loader cannot find, so asking blind meant the check tools threw on any machine
        // without the Vulkan SDK — including a fresh clone of this repository, where they are
        // the first thing anyone would run.
        const string ValidationLayer = "VK_LAYER_KHRONOS_validation";
        ValidationLayerMissing = validate && !LayerIsInstalled(ValidationLayer);
        var layers = validate && !ValidationLayerMissing
            ? new[] { ValidationLayer }
            : Array.Empty<string>();
        var layerPtr = layers.Length > 0 ? (byte**)SilkMarshal.StringArrayToPtr(layers) : null;

        // Synchronization validation, which the layer does not run unless asked. The ordinary
        // checks say nothing about whether one queue's writes are visible to another's reads,
        // and uploading on a second queue is exactly that question.
        var syncValidation = stackalloc ValidationFeatureEnableEXT[1]
            { ValidationFeatureEnableEXT.SynchronizationValidationExt };
        var validationFeatures = new ValidationFeaturesEXT
        {
            SType = StructureType.ValidationFeaturesExt,
            EnabledValidationFeatureCount = 1,
            PEnabledValidationFeatures = syncValidation,
        };

        var ici = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
            PNext = layers.Length > 0 ? &validationFeatures : null,
            PApplicationInfo = &appInfo,
            EnabledExtensionCount = (uint)instExt.Length,
            PpEnabledExtensionNames = instExtPtr,
            EnabledLayerCount = (uint)layers.Length,
            PpEnabledLayerNames = layerPtr,
        };
        Check(Api.CreateInstance(&ici, null, out Instance), "vkCreateInstance");
        SilkMarshal.Free((nint)appName);
        SilkMarshal.Free((nint)instExtPtr);
        if (layerPtr is not null) SilkMarshal.Free((nint)layerPtr);

        if (validate && !ValidationLayerMissing && Api.TryGetInstanceExtension(Instance, out ExtDebugUtils debug))
        {
            _debug = debug;
            _callbackKeepAlive = OnValidationMessage;
            var mci = new DebugUtilsMessengerCreateInfoEXT
            {
                SType = StructureType.DebugUtilsMessengerCreateInfoExt,
                MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt
                                | DebugUtilsMessageSeverityFlagsEXT.WarningBitExt,
                MessageType = DebugUtilsMessageTypeFlagsEXT.GeneralBitExt
                            | DebugUtilsMessageTypeFlagsEXT.ValidationBitExt
                            | DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt,
                PfnUserCallback = (PfnDebugUtilsMessengerCallbackEXT)_callbackKeepAlive,
            };
            debug.CreateDebugUtilsMessenger(Instance, &mci, null, out _messenger);
        }

        // ---- physical device: the same GPU the compositor is on, or there is nothing to share ----
        uint n = 0;
        Api.EnumeratePhysicalDevices(Instance, ref n, null);
        var devices = new PhysicalDevice[n];
        fixed (PhysicalDevice* p = devices) Api.EnumeratePhysicalDevices(Instance, ref n, p);
        if (n == 0) throw new InvalidOperationException("no Vulkan physical devices");

        PhysicalDevice? chosen = null;
        foreach (var d in devices)
        {
            var idProps = new PhysicalDeviceIDProperties { SType = StructureType.PhysicalDeviceIDProperties };
            var props2 = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &idProps };
            Api.GetPhysicalDeviceProperties2(d, &props2);

            var uuid = new byte[16];
            for (int i = 0; i < 16; i++) uuid[i] = idProps.DeviceUuid[i];
            var luid = new byte[8];
            for (int i = 0; i < 8; i++) luid[i] = idProps.DeviceLuid[i];

            var match = (wantUuid is not null && uuid.AsSpan().SequenceEqual(wantUuid))
                     || (wantLuid is not null && luid.AsSpan().SequenceEqual(wantLuid));
            if (chosen is null || match)
            {
                chosen = d;
                DeviceUuid = uuid;
                DeviceName = SilkMarshal.PtrToString((nint)props2.Properties.DeviceName) ?? "";
                DeviceClass = props2.Properties.DeviceType switch
                {
                    PhysicalDeviceType.DiscreteGpu => TileRidge.Gl.GpuClass.Discrete,
                    PhysicalDeviceType.IntegratedGpu => TileRidge.Gl.GpuClass.Integrated,
                    PhysicalDeviceType.Cpu => TileRidge.Gl.GpuClass.Software,
                    // VirtualGpu, and Other, which is what a translation layer tends to say.
                    _ => TileRidge.Gl.GpuClass.Unknown,
                };
                if (match) break;
            }
        }
        Physical = chosen!.Value;

        // ---- queue family with graphics ----
        uint qn = 0;
        Api.GetPhysicalDeviceQueueFamilyProperties(Physical, ref qn, null);
        var families = new QueueFamilyProperties[qn];
        fixed (QueueFamilyProperties* p = families) Api.GetPhysicalDeviceQueueFamilyProperties(Physical, ref qn, p);
        QueueFamily = uint.MaxValue;
        for (uint i = 0; i < qn; i++)
            if ((families[i].QueueFlags & QueueFlags.GraphicsBit) != 0) { QueueFamily = i; break; }
        if (QueueFamily == uint.MaxValue) throw new InvalidOperationException("no graphics queue family");
        QueueFamilyCount = families[QueueFamily].QueueCount;

        // ---- logical device ----
        // Two queues where the family has them: the second is for uploading on a worker thread
        // while the first draws. Both from the graphics family rather than a transfer-only one,
        // because the mip chain is built with vkCmdBlitImage and blitting needs graphics.
        // Set TILERIDGE_VK_SINGLE_QUEUE=1 to make this device behave like one whose graphics
        // family offers a single queue, which plenty do. The upload worker then has nowhere to
        // submit and the inline path is used instead.
        var oneQueueOnly = Environment.GetEnvironmentVariable("TILERIDGE_VK_SINGLE_QUEUE") == "1";
        var queueCount = oneQueueOnly ? 1u : Math.Min(2u, QueueFamilyCount);
        var priorities = stackalloc float[2] { 1.0f, 0.5f };
        var qci = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = QueueFamily,
            QueueCount = queueCount,
            PQueuePriorities = priorities,
        };
        // What is available, asked of the device rather than assumed.
        uint extCount = 0;
        Api.EnumerateDeviceExtensionProperties(Physical, (byte*)null, ref extCount, null);
        var available = new ExtensionProperties[extCount];
        fixed (ExtensionProperties* p = available)
            Api.EnumerateDeviceExtensionProperties(Physical, (byte*)null, ref extCount, p);
        var have = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in available)
            have.Add(SilkMarshal.PtrToString((nint)e.ExtensionName) ?? "");

        var devExtList = new List<string>
        {
            "VK_KHR_external_memory", "VK_KHR_external_memory_win32",
            "VK_KHR_external_semaphore", "VK_KHR_external_semaphore_win32",
            "VK_KHR_dedicated_allocation", "VK_KHR_get_memory_requirements2",
            // Per-tile textures without a descriptor pool to size, reset and overflow.
            "VK_KHR_push_descriptor",
        };
        // Free video memory on any vendor, unlike the NVIDIA-only query the GL backend uses.
        HasMemoryBudget = have.Contains("VK_EXT_memory_budget");
        if (HasMemoryBudget) devExtList.Add("VK_EXT_memory_budget");

        // Ray query needs all three: the structures to trace against, the shader instruction
        // itself, and the deferred-operation plumbing the structure extension depends on.
        var rayExtensions = new[]
        {
            "VK_KHR_acceleration_structure", "VK_KHR_ray_query", "VK_KHR_deferred_host_operations",
        };
        // Set TILERIDGE_VK_NO_RAYQUERY=1 to make this device behave like one without ray tracing.
        // Otherwise that path is only ever exercised on hardware nobody here has.
        var forcedOff = Environment.GetEnvironmentVariable("TILERIDGE_VK_NO_RAYQUERY") == "1";
        SupportsRayQuery = !forcedOff && rayExtensions.All(have.Contains);
        if (SupportsRayQuery) devExtList.AddRange(rayExtensions);
        devExtList.RemoveAll(e => !have.Contains(e) && e != "VK_KHR_push_descriptor");

        // Asked of the device before being asked for: an extension being present does not mean
        // its feature is.
        var rayQueryFeatures = new PhysicalDeviceRayQueryFeaturesKHR
        {
            SType = StructureType.PhysicalDeviceRayQueryFeaturesKhr,
        };
        var asFeatures = new PhysicalDeviceAccelerationStructureFeaturesKHR
        {
            SType = StructureType.PhysicalDeviceAccelerationStructureFeaturesKhr,
            PNext = &rayQueryFeatures,
        };
        if (SupportsRayQuery)
        {
            var probe = new PhysicalDeviceFeatures2
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                PNext = &asFeatures,
            };
            Api.GetPhysicalDeviceFeatures2(Physical, &probe);
            SupportsRayQuery = asFeatures.AccelerationStructure && rayQueryFeatures.RayQuery;
            if (!SupportsRayQuery) devExtList.RemoveAll(rayExtensions.Contains);
        }

        var devExt = devExtList.ToArray();
        var devExtPtr = (byte**)SilkMarshal.StringArrayToPtr(devExt);

        // Dynamic rendering is core in 1.3 but still has to be switched on. Buffer device
        // addresses are how an acceleration structure is told where its geometry lives.
        var v12 = new PhysicalDeviceVulkan12Features
        {
            SType = StructureType.PhysicalDeviceVulkan12Features,
            BufferDeviceAddress = SupportsRayQuery,
            PNext = SupportsRayQuery ? &asFeatures : null,
        };
        var v13 = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            DynamicRendering = true,
            Synchronization2 = true,
            PNext = &v12,
        };
        Api.GetPhysicalDeviceFeatures(Physical, out var supported);
        var features = new PhysicalDeviceFeatures
        {
            // Optional in Vulkan, so it must be asked for. The ground is unreadable at a shallow
            // angle without it, which is the whole point of a tilted map.
            SamplerAnisotropy = supported.SamplerAnisotropy,
            FillModeNonSolid = supported.FillModeNonSolid,
        };
        SupportsAnisotropy = supported.SamplerAnisotropy;
        Api.GetPhysicalDeviceProperties(Physical, out var limits);
        MaxAnisotropy = limits.Limits.MaxSamplerAnisotropy;
        MaxSampleCount = (int)SampleCountOf(limits.Limits.FramebufferColorSampleCounts
                                          & limits.Limits.FramebufferDepthSampleCounts);
        TimestampPeriodNs = limits.Limits.TimestampPeriod;

        var dci = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo,
            PNext = &v13,
            PEnabledFeatures = &features,
            QueueCreateInfoCount = 1,
            PQueueCreateInfos = &qci,
            EnabledExtensionCount = (uint)devExt.Length,
            PpEnabledExtensionNames = devExtPtr,
        };
        Check(Api.CreateDevice(Physical, &dci, null, out Device), "vkCreateDevice");
        SilkMarshal.Free((nint)devExtPtr);

        Api.GetDeviceQueue(Device, QueueFamily, 0, out Queue);
        if (queueCount > 1)
        {
            Api.GetDeviceQueue(Device, QueueFamily, 1, out TransferQueue);
            HasTransferQueue = true;
        }

        if (!Api.TryGetDeviceExtension(Instance, Device, out MemWin32))
            throw new InvalidOperationException("VK_KHR_external_memory_win32 not available");
        if (!Api.TryGetDeviceExtension(Instance, Device, out SemWin32))
            throw new InvalidOperationException("VK_KHR_external_semaphore_win32 not available");
        if (!Api.TryGetDeviceExtension(Instance, Device, out PushDescriptor))
            throw new InvalidOperationException("VK_KHR_push_descriptor not available");

        if (SupportsRayQuery)
        {
            if (Api.TryGetDeviceExtension(Instance, Device, out KhrAccelerationStructure accel))
                AccelerationStructure = accel;
            else
                SupportsRayQuery = false;   // advertised, not loadable: treat it as absent
        }
    }

    private uint OnValidationMessage(DebugUtilsMessageSeverityFlagsEXT severity,
        DebugUtilsMessageTypeFlagsEXT types, DebugUtilsMessengerCallbackDataEXT* data, void* user)
    {
        var text = SilkMarshal.PtrToString((nint)data->PMessage) ?? "";
        if ((severity & DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt) != 0) ValidationErrors++;
        else ValidationWarnings++;
        if (ValidationMessages.Count < 40) ValidationMessages.Add($"[{severity}] {text}");
        Console.Error.WriteLine($"[vulkan {severity}] {text}");
        return Vk.False;
    }

    /// <summary>The best depth format this device actually supports, highest precision first.</summary>
    public Format PickDepthFormat()
    {
        foreach (var f in new[] { Format.D32Sfloat, Format.X8D24UnormPack32, Format.D24UnormS8Uint, Format.D16Unorm })
        {
            Api.GetPhysicalDeviceFormatProperties(Physical, f, out var props);
            if ((props.OptimalTilingFeatures & FormatFeatureFlags.DepthStencilAttachmentBit) != 0) return f;
        }
        throw new InvalidOperationException("no usable depth format");
    }

    /// <summary>Depth bits the chosen format carries, for the engine's near-plane decision.</summary>
    public static int DepthBitsOf(Format f) => f switch
    {
        Format.D32Sfloat or Format.D32SfloatS8Uint => 32,
        Format.X8D24UnormPack32 or Format.D24UnormS8Uint => 24,
        Format.D16Unorm or Format.D16UnormS8Uint => 16,
        _ => 0,
    };

    /// <summary>
    /// A binary semaphore another process's compositor can wait on or signal.
    ///
    /// The handle is an NT handle, which is what Avalonia reports it accepts when it is itself
    /// running on Vulkan.
    /// </summary>
    public (Semaphore Semaphore, nint Handle) CreateExportableSemaphore()
    {
        var export = new ExportSemaphoreCreateInfo
        {
            SType = StructureType.ExportSemaphoreCreateInfo,
            HandleTypes = ExternalSemaphoreHandleTypeFlags.OpaqueWin32Bit,
        };
        var sci = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo, PNext = &export };
        Check(Api.CreateSemaphore(Device, &sci, null, out var sem), "vkCreateSemaphore");

        var get = new SemaphoreGetWin32HandleInfoKHR
        {
            SType = StructureType.SemaphoreGetWin32HandleInfoKhr,
            Semaphore = sem,
            HandleType = ExternalSemaphoreHandleTypeFlags.OpaqueWin32Bit,
        };
        nint handle;
        Check(SemWin32.GetSemaphoreWin32Handle(Device, &get, &handle), "vkGetSemaphoreWin32HandleKHR");
        return (sem, handle);
    }

    public uint FindMemoryType(uint typeBits, MemoryPropertyFlags want)
    {
        Api.GetPhysicalDeviceMemoryProperties(Physical, out var props);
        for (uint i = 0; i < props.MemoryTypeCount; i++)
            if ((typeBits & (1u << (int)i)) != 0 && (props.MemoryTypes[(int)i].PropertyFlags & want) == want)
                return i;
        throw new InvalidOperationException("no suitable memory type");
    }

    public static void Check(Result r, string what)
    {
        if (r != Result.Success) throw new InvalidOperationException($"{what} failed: {r}");
    }

    /// <summary>
    /// Idempotent, so a caller can tear the device down at a chosen moment and still leave it in
    /// a using. Destroying the device is where the validation layer reports every object that
    /// was never freed, and that report is worth reading before the program ends rather than
    /// after the counts have been printed.
    /// </summary>
    public void Dispose()
    {
        if (Device.Handle != 0)
        {
            Api.DeviceWaitIdle(Device);
            Api.DestroyDevice(Device, null);
            Device = default;
        }
        if (_debug is not null && _messenger.Handle != 0)
        {
            _debug.DestroyDebugUtilsMessenger(Instance, _messenger, null);
            _messenger = default;
        }
        if (Instance.Handle != 0)
        {
            _debug?.Dispose();
            _debug = null;
            Api.DestroyInstance(Instance, null);
            Instance = default;
            Api.Dispose();
        }
    }
}
