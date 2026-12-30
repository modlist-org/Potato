# Specialized passes from PR 21

`BuildPortable.py` uses Unity 6000.3.25f1 and `PackSpecial.py` to build the same
27 filter combinations, zero-radius movie blur, motion blur and 22 decoration
variants for OpenGL Core, Vulkan, Direct3D 11 and Metal. The existing GL packs
still supply the general shaders. Run the player probe `decogpu45` to check
that each decoration group and the specialized filter path actually loaded.

Linux tests used an isolated player with `-force-glcore` and `-force-vulkan`.
The launcher skipped the unused private chart and selected the requested API.
The filter-chain comparison counts RGB and reports alpha separately. Its RGB
check alone does not establish identical alpha or equal frame times.

Both runs passed `decogpu45`, including all 22 decoration variants, 27/27
filter combinations, 2,000 randomized chains with zero RGB mismatches and
400 occlusion frames matching stock. Both reported alpha differences.
OpenGL Core skipped 3,480 of 11,678 filter passes and Vulkan skipped 3,459.
These counts include idle filters and are not a speedup measurement.

Both Linux APIs enabled the full motion-blur replacement. The RGBA self-test
checks two sizes, three camera motions and empty, populated and cleared depth
buffers. The player probe now fails if the gather falls back to stock.
GLCore needed point-clamp tile reads, explicit vertex selection and no
top-origin velocity flip. Vulkan needed an unrolled depth gather. Both needed
a loop for the empty-depth gather to avoid one-channel rounding errors in
camera pans. The separate zero-radius movie blur passed on OpenGL Core only.

On Windows Direct3D 11 (RTX 5060) the 27 filter runs of the portable bundle
were exact, but its motion blur failed the self-test. Direct3D 11 therefore
keeps the programs of `BuildDirect3D11.py`, built before `MotionBlur.shader`
was ported. They pass, including the new camera pan. Rebuilding them needs the
self-test on a real Windows player.

Windows Vulkan and macOS Metal were compiled only. Their
driver self-tests and performance still need verification on those systems.

The managed suite without Seedbean and Quartz fails the zero-allocation pose
check (73,904 bytes). A clean export of `d117698` reproduces the same count.
