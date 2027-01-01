# CLS camera and retracting floors

The additive game-to-editor test starts with 47 degrees of rotation and
checks both the VFX angle and camera transform. Linux OpenGL Core and Vulkan
passed that check. The Mono verifier covered replay after dropping a fully
packed leaf next to a retracting range. Seedbean and Quartz suites were omitted.

On OpenGL Core a temporary player probe opened a copy of Workshop 2129051959
(Tempest), started at tile 531 and reached 679. A camera centered on the
first circle compared the instanced and dynamic paths over 783 passes:
26,062,760 floor pixels, no RGB differences. The second circle was not tested.

The general `floorgpu45` probe passed on OpenGL Core. Vulkan failed its
exact animated RGB comparison (2,007 differences; the first was one green
level). Similar discrepancies predate this change; see checkpoint-verification.md.
Windows D3D11/Vulkan and macOS Metal were not run. No shaders changed.
