namespace PyrolinkVR.Codec;

/// <summary>
/// The Vulkan state the codec's device owns and we borrow: queue, command pool and
/// memory types.
/// </summary>
/// <remarks>
/// <para>
/// Owned by <see cref="CodecDevice"/> and disposed before it, because everything here
/// belongs to the codec's VkDevice. Nothing in this type destroys a device-level
/// object the codec created; it only frees what it allocated itself.
/// </para>
/// <para>
/// One command pool, one queue, one recording command buffer at a time. That is
/// sufficient because a synchronous encode already serialises the GPU work: there is
/// no overlap to exploit.
/// </para>
/// </remarks>
internal sealed unsafe class GpuContext : IDisposable
{
    private readonly object _submitLock = new();
    private readonly Vulkan.VkPhysicalDeviceMemoryProperties _memoryProperties;
    private nint _device;
    private nint _physicalDevice;
    private nint _queue;
    private ulong _commandPool;
    private nint _commandBuffer;
    private bool _disposed;

    private GpuContext(
        nint device, nint physicalDevice, nint queue, ulong commandPool, nint commandBuffer,
        in Vulkan.VkPhysicalDeviceMemoryProperties memoryProperties, string? deviceName, byte[]? deviceLuid)
    {
        _device = device;
        _physicalDevice = physicalDevice;
        _queue = queue;
        _commandPool = commandPool;
        _commandBuffer = commandBuffer;
        _memoryProperties = memoryProperties;
        DeviceName = deviceName;
        DeviceLuid = deviceLuid;
    }

    internal nint Device => _device;
    internal string? DeviceName { get; }
    internal byte[]? DeviceLuid { get; }

    internal static GpuContext Create(nint codecDevice)
    {
        NativeMethods.DeviceGetVkDeviceHandles(codecDevice, out _, out var physicalDevice, out var device);
        if (device == 0)
            throw new PyrowaveException(PyrowaveResult.ErrorNoVulkan, "the codec device exposed no VkDevice");

        string? deviceName = null;
        if (Vulkan.vkGetPhysicalDeviceProperties != null)
        {
            var props = stackalloc byte[1024];
            Vulkan.vkGetPhysicalDeviceProperties(physicalDevice, props);
            // VkPhysicalDeviceProperties: deviceName[256] starts at byte offset 20.
            var len = 0;
            while (len < 255 && props[20 + len] != 0) len++;
            if (len > 0)
                deviceName = System.Text.Encoding.UTF8.GetString(props + 20, len).Trim();
        }

        byte[]? deviceLuid = null;
        if (Vulkan.vkGetPhysicalDeviceProperties2 != null)
        {
            var idProps = new Vulkan.VkPhysicalDeviceIDProperties
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES,
            };
            var props2 = stackalloc byte[1024];
            new Span<byte>(props2, 1024).Clear();
            *(uint*)props2 = Vulkan.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2;
            *(nint*)(props2 + 8) = (nint)(&idProps);
            Vulkan.vkGetPhysicalDeviceProperties2(physicalDevice, props2);
            if (idProps.DeviceLuidValid != 0)
            {
                deviceLuid = new byte[8];
                for (var i = 0; i < 8; i++) deviceLuid[i] = idProps.DeviceLuid[i];
            }
        }

        // The codec picks the queue family; find the compute one so our uploads land on
        // the same queue class the encoder submits to.
        uint familyCount = 0;
        Vulkan.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, null);
        if (familyCount == 0)
            throw new PyrowaveException(PyrowaveResult.ErrorNoVulkan, "the codec's physical device reported no queue families");

        var families = new Vulkan.VkQueueFamilyProperties[familyCount];
        fixed (Vulkan.VkQueueFamilyProperties* familiesPtr = families)
            Vulkan.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, familiesPtr);

        uint computeFamily = uint.MaxValue;
        for (uint i = 0; i < familyCount; i++)
        {
            if ((families[i].QueueFlags & Vulkan.VK_QUEUE_COMPUTE_BIT) != 0)
            {
                computeFamily = i;
                break;
            }
        }
        if (computeFamily == uint.MaxValue)
            throw new PyrowaveException(PyrowaveResult.ErrorNoVulkan, "the codec's physical device has no compute queue family");

        nint queue = 0;
        Vulkan.vkGetDeviceQueue(device, computeFamily, 0, &queue);
        if (queue == 0)
            throw new PyrowaveException(PyrowaveResult.ErrorNoVulkan, "vkGetDeviceQueue returned a null compute queue");

        var poolInfo = new Vulkan.VkCommandPoolCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
            Flags = Vulkan.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
            QueueFamilyIndex = computeFamily,
        };
        ulong pool = 0;
        var result = Vulkan.vkCreateCommandPool(device, &poolInfo, 0, &pool);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateCommandPool failed (VkResult {result})");

        var allocInfo = new Vulkan.VkCommandBufferAllocateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
            CommandPool = (nint)pool,
            Level = Vulkan.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
            CommandBufferCount = 1,
        };
        nint commandBuffer = 0;
        result = Vulkan.vkAllocateCommandBuffers(device, &allocInfo, &commandBuffer);
        if (result != Vulkan.VK_SUCCESS)
        {
            Vulkan.vkDestroyCommandPool(device, pool, 0);
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkAllocateCommandBuffers failed (VkResult {result})");
        }

        Vulkan.VkPhysicalDeviceMemoryProperties memProps;
        Vulkan.vkGetPhysicalDeviceMemoryProperties(physicalDevice, &memProps);

        return new GpuContext(device, physicalDevice, queue, pool, commandBuffer, in memProps, deviceName, deviceLuid);
    }

    /// <summary>
    /// Memory type index satisfying <paramref name="typeBits"/> and
    /// <paramref name="requiredFlags"/>.
    /// </summary>
    /// <remarks>
    /// Device-local is preferred for images and host-visible for staging, but Vulkan
    /// permits either to be missing in principle, so the caller passes the flags it
    /// actually needs and this returns the first match.
    /// </remarks>
    internal uint FindMemoryType(uint typeBits, uint requiredFlags)
    {
        for (var i = 0; i < _memoryProperties.MemoryTypeCount && i < 32; i++)
        {
            var type = _memoryProperties.GetMemoryType(i);
            if ((typeBits & (1u << i)) != 0 && (type.PropertyFlags & requiredFlags) == requiredFlags)
                return (uint)i;
        }

        throw new PyrowaveException(
            PyrowaveResult.ErrorOutOfDeviceMemory,
            $"no Vulkan memory type satisfies flags 0x{requiredFlags:X} (available bit mask 0x{typeBits:X})");
    }

    /// <summary>
    /// Allocates a <c>HOST_VISIBLE | HOST_COHERENT</c> buffer and binds its backing memory.
    /// Cleans up on any failure so callers never leak partial Vulkan objects.
    /// </summary>
    internal void CreateHostBuffer(ulong byteCount, uint usage, string label, out ulong buffer, out ulong memory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var bufferInfo = new Vulkan.VkBufferCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = byteCount,
            Usage = usage,
            SharingMode = Vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };

        ulong buf = 0;
        ulong mem = 0;
        var result = Vulkan.vkCreateBuffer(_device, &bufferInfo, 0, &buf);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateBuffer ({label}) failed (VkResult {result})");

        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetBufferMemoryRequirements(_device, buf, &requirements);

            var hostVisible = FindMemoryType(
                requirements.MemoryTypeBits,
                Vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | Vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);

            var allocateInfo = new Vulkan.VkMemoryAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = hostVisible,
            };
            result = Vulkan.vkAllocateMemory(_device, &allocateInfo, 0, &mem);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory ({label}) failed (VkResult {result})");

            result = Vulkan.vkBindBufferMemory(_device, buf, mem, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindBufferMemory ({label}) failed (VkResult {result})");

            buffer = buf;
            memory = mem;
        }
        catch
        {
            if (mem != 0) Vulkan.vkFreeMemory(_device, mem, 0);
            if (buf != 0) Vulkan.vkDestroyBuffer(_device, buf, 0);
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="record"/> on a one-time-submit command buffer and waits for
    /// the queue to drain.
    /// </summary>
    /// <remarks>
    /// The wait is not laziness: <see cref="CodecEncoder"/>'s GPU encode is synchronous
    /// too, so there is never CPU work to overlap here, and returning before the upload
    /// completed would let the encoder sample a half-written image.
    /// </remarks>
    internal void SubmitAndWait(
        delegate* unmanaged<nint, void*, void> record,
        void* state,
        ulong waitSemaphore = 0,
        ulong waitValue = 0)
    {
        lock (_submitLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var commandBuffer = _commandBuffer;

            var beginInfo = new Vulkan.VkCommandBufferBeginInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                Flags = Vulkan.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
            };
            var result = Vulkan.vkBeginCommandBuffer(commandBuffer, &beginInfo);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBeginCommandBuffer failed (VkResult {result})");

            record(commandBuffer, state);

            result = Vulkan.vkEndCommandBuffer(commandBuffer);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkEndCommandBuffer failed (VkResult {result})");

            var waitSem = waitSemaphore;
            var waitVal = waitValue;
            var waitStage = Vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT;
            var timelineInfo = new Vulkan.VkTimelineSemaphoreSubmitInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO,
                WaitSemaphoreValueCount = waitSem != 0 ? 1u : 0u,
                PWaitSemaphoreValues = waitSem != 0 ? (nint)(&waitVal) : 0,
            };
            var submitInfo = new Vulkan.VkSubmitInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_SUBMIT_INFO,
                PNext = waitSem != 0 ? (nint)(&timelineInfo) : 0,
                WaitSemaphoreCount = waitSem != 0 ? 1u : 0u,
                PWaitSemaphores = waitSem != 0 ? (nint)(&waitSem) : 0,
                PWaitDstStageMask = waitSem != 0 ? (nint)(&waitStage) : 0,
                CommandBufferCount = 1,
                PCommandBuffers = (nint)(&commandBuffer),
            };
            result = Vulkan.vkQueueSubmit(_queue, 1, &submitInfo, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkQueueSubmit failed (VkResult {result})");

            result = Vulkan.vkQueueWaitIdle(_queue);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkQueueWaitIdle failed (VkResult {result})");
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> into a host-visible staging buffer and reads it
    /// straight back. Test-only: it exercises exactly the mapping half of an upload with
    /// no GPU commands involved, so a failure here is a Vulkan binding bug rather than a
    /// synchronisation bug.
    /// </summary>
    internal void VerifyHostMappingRoundTrip(byte[] source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CreateHostBuffer((ulong)source.Length, Vulkan.VK_BUFFER_USAGE_TRANSFER_SRC_BIT, "round-trip", out var buffer, out var memory);
        try
        {
            void* mapped = null;
            var result = Vulkan.vkMapMemory(_device, memory, 0, (ulong)source.Length, 0, &mapped);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkMapMemory failed (VkResult {result})");

            byte[] readBack;
            try
            {
                fixed (byte* from = source)
                    Buffer.MemoryCopy(from, mapped, source.Length, source.Length);
                readBack = new byte[source.Length];
                fixed (byte* to = readBack)
                    Buffer.MemoryCopy(mapped, to, source.Length, source.Length);
            }
            finally
            {
                Vulkan.vkUnmapMemory(_device, memory);
            }

            if (!readBack.AsSpan().SequenceEqual(source))
            {
                var firstDifference = 0;
                while (firstDifference < source.Length && readBack[firstDifference] == source[firstDifference])
                    firstDifference++;
                throw new PyrowaveException(
                    PyrowaveResult.ErrorGeneric,
                    $"host mapping did not round-trip: first difference at byte {firstDifference} " +
                    $"(wrote {source[firstDifference]}, read {readBack[firstDifference]})");
            }
        }
        finally
        {
            if (memory != 0) Vulkan.vkFreeMemory(_device, memory, 0);
            if (buffer != 0) Vulkan.vkDestroyBuffer(_device, buffer, 0);
        }
    }

    internal void UnmapMemory(ulong memory)
    {
        if (memory != 0 && !_disposed)
            Vulkan.vkUnmapMemory(_device, memory);
    }

    internal void DestroyImage(ulong image)
    {
        if (image != 0 && !_disposed)
            Vulkan.vkDestroyImage(_device, image, 0);
    }

    internal void FreeMemory(ulong memory)
    {
        if (memory != 0 && !_disposed)
            Vulkan.vkFreeMemory(_device, memory, 0);
    }

    internal void DestroyBuffer(ulong buffer)
    {
        if (buffer != 0 && !_disposed)
            Vulkan.vkDestroyBuffer(_device, buffer, 0);
    }

    private nint _vkWaitSemaphoresPtr;
    private bool _vkWaitSemaphoresResolved;

    internal bool WaitTimelineSemaphore(ulong semaphore, ulong value, ulong timeoutNs = 50_000_000)
    {
        if (_disposed || _device == 0 || semaphore == 0)
            return false;

        if (!_vkWaitSemaphoresResolved)
        {
            nint fnPtr;
            fixed (byte* procName = "vkWaitSemaphores\0"u8)
                fnPtr = Vulkan.vkGetDeviceProcAddr(_device, procName);
            if (fnPtr == 0)
            {
                fixed (byte* procName = "vkWaitSemaphoresKHR\0"u8)
                    fnPtr = Vulkan.vkGetDeviceProcAddr(_device, procName);
            }
            _vkWaitSemaphoresPtr = fnPtr;
            _vkWaitSemaphoresResolved = true;
        }
        if (_vkWaitSemaphoresPtr == 0)
            return false;

        var waitFn = (delegate* unmanaged<nint, Vulkan.VkSemaphoreWaitInfo*, ulong, int>)_vkWaitSemaphoresPtr;
        var sem = semaphore;
        var val = value;
        var info = new Vulkan.VkSemaphoreWaitInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
            Flags = 0,
            SemaphoreCount = 1,
            PSemaphores = &sem,
            PValues = &val,
        };
        return waitFn(_device, &info, timeoutNs) == Vulkan.VK_SUCCESS;
    }

    internal void DestroySemaphore(ulong semaphore)
    {
        if (semaphore != 0 && !_disposed)
        {
            Vulkan.vkDeviceWaitIdle(_device);
            Vulkan.vkDestroySemaphore(_device, semaphore, 0);
        }
    }

    internal ulong TryImportD3D11Fence(string namedNtHandle)
    {
        if (_disposed || _device == 0 || string.IsNullOrEmpty(namedNtHandle))
            return 0;
        // vkImportSemaphoreWin32HandleKHR is a Windows-only extension; asking for it elsewhere
        // would just return a null proc address, but the guard makes the intent explicit.
        if (!OperatingSystem.IsWindows())
            return 0;

        nint fnPtr;
        fixed (byte* procName = "vkImportSemaphoreWin32HandleKHR\0"u8)
            fnPtr = Vulkan.vkGetDeviceProcAddr(_device, procName);
        if (fnPtr == 0)
            return 0;

        var vkImportSemaphoreWin32HandleKHR =
            (delegate* unmanaged<nint, Vulkan.VkImportSemaphoreWin32HandleInfoKHR*, int>)fnPtr;

        var typeInfo = new Vulkan.VkSemaphoreTypeCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
            SemaphoreType = Vulkan.VK_SEMAPHORE_TYPE_TIMELINE,
            InitialValue = 0,
        };
        var createInfo = new Vulkan.VkSemaphoreCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO,
            PNext = (nint)(&typeInfo),
        };
        ulong semaphore = 0;
        if (Vulkan.vkCreateSemaphore(_device, &createInfo, 0, &semaphore) != Vulkan.VK_SUCCESS || semaphore == 0)
            return 0;

        fixed (char* namePtr = namedNtHandle)
        {
            var importInfo = new Vulkan.VkImportSemaphoreWin32HandleInfoKHR
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_IMPORT_SEMAPHORE_WIN32_HANDLE_INFO_KHR,
                Semaphore = semaphore,
                HandleType = Vulkan.VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_D3D12_FENCE_BIT,
                Handle = 0,
                Name = (nint)namePtr,
            };
            var res = vkImportSemaphoreWin32HandleKHR(_device, &importInfo);
            if (res != Vulkan.VK_SUCCESS)
            {
                Vulkan.vkDestroySemaphore(_device, semaphore, 0);
                return 0;
            }
        }
        return semaphore;
    }

    internal ulong TryImportOpaqueFdSemaphore(int fd)
    {
        if (_disposed || _device == 0 || fd < 0 || !OperatingSystem.IsLinux())
            return 0;

        nint fnPtr;
        fixed (byte* procName = "vkImportSemaphoreFdKHR\0"u8)
            fnPtr = Vulkan.vkGetDeviceProcAddr(_device, procName);
        if (fnPtr == 0)
            return 0;

        var dupFd = LinuxFd.Dup(fd);
        if (dupFd < 0)
            return 0;

        var vkImportSemaphoreFdKHR =
            (delegate* unmanaged<nint, Vulkan.VkImportSemaphoreFdInfoKHR*, int>)fnPtr;

        var typeInfo = new Vulkan.VkSemaphoreTypeCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
            SemaphoreType = Vulkan.VK_SEMAPHORE_TYPE_TIMELINE,
            InitialValue = 0,
        };
        var createInfo = new Vulkan.VkSemaphoreCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO,
            PNext = (nint)(&typeInfo),
        };
        ulong semaphore = 0;
        if (Vulkan.vkCreateSemaphore(_device, &createInfo, 0, &semaphore) != Vulkan.VK_SUCCESS || semaphore == 0)
        {
            LinuxFd.Close(dupFd);
            return 0;
        }

        var importInfo = new Vulkan.VkImportSemaphoreFdInfoKHR
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_IMPORT_SEMAPHORE_FD_INFO_KHR,
            Semaphore = semaphore,
            HandleType = Vulkan.VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT,
            Fd = dupFd,
        };
        var res = vkImportSemaphoreFdKHR(_device, &importInfo);
        if (res != Vulkan.VK_SUCCESS)
        {
            LinuxFd.Close(dupFd);
            Vulkan.vkDestroySemaphore(_device, semaphore, 0);
            return 0;
        }
        return semaphore;
    }

    internal static class LinuxFd
    {
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "dup")]
        internal static extern int Dup(int oldfd);

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "close")]
        internal static extern int Close(int fd);
    }

    public void Dispose()
    {
        lock (_submitLock)
        {
            if (_disposed) return;
            _disposed = true;

            // The codec destroys the device and assumes the GPU is idle; wait so its own
            // teardown does not race a queued submission.
            if (_device != 0)
                Vulkan.vkDeviceWaitIdle(_device);
            if (_commandBuffer != 0 && _commandPool != 0)
            {
                var cmd = _commandBuffer;
                Vulkan.vkFreeCommandBuffers(_device, _commandPool, 1, &cmd);
                _commandBuffer = 0;
            }
            if (_commandPool != 0)
                Vulkan.vkDestroyCommandPool(_device, _commandPool, 0);

            _commandPool = 0;
            _queue = 0;
            _physicalDevice = 0;
            _device = 0;
        }
    }
}