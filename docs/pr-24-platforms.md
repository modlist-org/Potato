# PR 24 platform checks

Built the 32 filter combinations with Unity 6000.3.25f1 using `BuildPortable.py`
and its `PackSpecial.py` step. Direct3D 11 retains the PR's dedicated special
bundle for motion blur and filter joins. The other APIs use the rebuilt packs.

Linux OpenGL Core and Vulkan passed `POTATO_PROBE=decogpu45` with
`POTATO_API=glcore` and `POTATO_API=vulkan` respectively. Both loaded 32/32
exact joins, passed the motion-blur test, matched stock RGB on 2,000 random
chains and matched stock occlusion on 400 frames. Alpha differed on both.
The separate zero-radius Movie Blur shortcut passed on GL Core only.
Vulkan kept the stock path for that case.

Windows D3D11/Vulkan and macOS Metal were compiled only. Run the same
pixel comparisons on those systems before claiming runtime parity.

## CPU placement

Windows uses process CPU sets. Linux checks L3 size and membership in sysfs,
skips existing affinity restrictions and restores matching thread masks,
including those inherited during play. macOS uses `hw.cacheconfig` and a
Mach affinity tag. This is an advisory cache hint; macOS controls placement.
No qualifying shared L3 means no scheduling change, including on Apple
Silicon without multiple equal L3 domains. Linux and macOS need the native
library from `bash native/build.sh`. Keep it beside `Potato.dll`.

Linux x64 passed `tests/core_group.c` with simulated equal and unequal cache
groups and a real affinity change and restore in the test process. The test
host has a single L3, so multi-L3 gameplay and speedup remain unverified.
Windows x64 and macOS x64/arm64 libraries cross-compiled only.

The Linux Release package includes all four native binaries. `tests/run.sh`
passed with Seedbean and Quartz alpha-11 through alpha-14. The temporary
game directory used the local NeoUMM backup of Sapphire for installed-hook
tests. Standalone Mono emitted Unity internal-call warnings during the run.
