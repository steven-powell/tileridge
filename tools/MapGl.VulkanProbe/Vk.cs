using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;

namespace VkPresent;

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
    public KhrExternalMemoryWin32 MemWin32 = null!;
    public KhrExternalSemaphoreWin32 SemWin32 = null!;
    public string DeviceName = "";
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
        var appName = (byte*)SilkMarshal.StringToPtr("MapGl Vulkan probe");
        var appInfo = new ApplicationInfo
        {
            SType = StructureType.ApplicationInfo,
            PApplicationName = appName,
            PEngineName = appName,
            ApiVersion = Vk.Version12,
        };
        // Needed to read a device's UUID/LUID so the right GPU can be picked, and to negotiate
        // external memory at all.
        var wanted = new List<string>
        {
            "VK_KHR_get_physical_device_properties2", "VK_KHR_external_memory_capabilities",
            "VK_KHR_external_semaphore_capabilities",
        };
        if (validate) wanted.Add(ExtDebugUtils.ExtensionName);
        var instExt = wanted.ToArray();
        var instExtPtr = (byte**)SilkMarshal.StringArrayToPtr(instExt);

        // Enabled here rather than through VK_INSTANCE_LAYERS, which would also load the layer
        // into the host's own Vulkan instance and report its messages as ours.
        var layers = validate ? new[] { "VK_LAYER_KHRONOS_validation" } : Array.Empty<string>();
        var layerPtr = layers.Length > 0 ? (byte**)SilkMarshal.StringArrayToPtr(layers) : null;

        var ici = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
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

        if (validate && Api.TryGetInstanceExtension(Instance, out ExtDebugUtils debug))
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

        // ---- logical device ----
        float priority = 1f;
        var qci = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = QueueFamily,
            QueueCount = 1,
            PQueuePriorities = &priority,
        };
        var devExt = new[]
        {
            "VK_KHR_external_memory", "VK_KHR_external_memory_win32",
            "VK_KHR_external_semaphore", "VK_KHR_external_semaphore_win32",
            "VK_KHR_dedicated_allocation", "VK_KHR_get_memory_requirements2",
        };
        var devExtPtr = (byte**)SilkMarshal.StringArrayToPtr(devExt);
        var dci = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo,
            QueueCreateInfoCount = 1,
            PQueueCreateInfos = &qci,
            EnabledExtensionCount = (uint)devExt.Length,
            PpEnabledExtensionNames = devExtPtr,
        };
        Check(Api.CreateDevice(Physical, &dci, null, out Device), "vkCreateDevice");
        SilkMarshal.Free((nint)devExtPtr);

        Api.GetDeviceQueue(Device, QueueFamily, 0, out Queue);

        if (!Api.TryGetDeviceExtension(Instance, Device, out MemWin32))
            throw new InvalidOperationException("VK_KHR_external_memory_win32 not available");
        if (!Api.TryGetDeviceExtension(Instance, Device, out SemWin32))
            throw new InvalidOperationException("VK_KHR_external_semaphore_win32 not available");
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

    public void Dispose()
    {
        if (Device.Handle != 0) { Api.DeviceWaitIdle(Device); Api.DestroyDevice(Device, null); }
        if (_debug is not null && _messenger.Handle != 0) _debug.DestroyDebugUtilsMessenger(Instance, _messenger, null);
        _debug?.Dispose();
        if (Instance.Handle != 0) Api.DestroyInstance(Instance, null);
        Api.Dispose();
    }
}
