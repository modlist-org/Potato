# Native release checks

The Linux x64 player loaded PotatoNative during the `decogpu45` probe with
`-force-glcore` and `-force-vulkan`. Both passed. The Mono codec checks passed
for 224 files and 928 damaged inputs. The host was ineligible for CPU grouping.
Seedbean and Quartz fixtures were excluded.

Zig 0.17.1 cross-compiled Windows x64 and macOS x64 and arm64. Windows
Direct3D 11/Vulkan and macOS Metal were not run. Verify loading on both Mac
architectures with a distributed ZIP: macOS quarantine can prevent loading,
in which case Potato keeps the managed fallback. No shaders changed.
