# Vulkan interop probe

Not a product: the smallest program that proves a renderer with **its own Vulkan device** can put
pixels inside an Avalonia window. It clears a shared image to a colour that changes every frame
and hands it to Avalonia's compositor.

Run it, and the rectangle must change colour. Measured over three captures a second apart:
`#5B29FC`, `#14F178`, `#DF9807`.

What it establishes, and why a Vulkan map control would be built this way:

- There is **no `VulkanControlBase`**. `Avalonia.Vulkan` is for Avalonia's own Skia backend. A
  foreign renderer goes through `Compositor.TryGetCompositionGpuInterop()`, exports an image
  handle, and presents through a `CompositionDrawingSurface`.
- **The host must run in `Win32RenderingMode.Vulkan`.** In Avalonia's default ANGLE mode the
  compositor accepts only `D3D11TextureGlobalSharedHandle` / `D3D11TextureNtHandle`, synchronised
  by keyed mutex, and reports no semaphore types at all. In Vulkan mode it accepts
  `VulkanOpaqueNtHandle` with real semaphores. Probed, not assumed — see the table in the README.
- The image must be allocated **exportable and dedicated**, and handed over in the layout the
  compositor is told to expect (`VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL` here).
- Ownership passes through two semaphores: the renderer signals when the frame is done, the
  compositor signals when it has finished reading. The first frame must not wait on the second,
  because nothing has signalled it yet.
