# Third-party notices

The notices below cover third-party code and assets that HELM bundles, derives from headers, or loads at run time
from the user's system.

## Libraries (NuGet)

| Package | License |
|---|---|
| Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent | MIT |
| SkiaSharp (native `libSkiaSharp` via Avalonia.Desktop; wraps Skia) | MIT / BSD-3-Clause |
| HarfBuzzSharp (native `libHarfBuzzSharp` via Avalonia.Desktop; wraps HarfBuzz) | MIT / Old MIT |
| CommunityToolkit.Mvvm | MIT |
| Tomlyn | BSD-2-Clause |

## Fonts

Embedded in the application as resources; their license texts ship next to the binary
(`Assets/Fonts/Barlow-OFL.txt`, `Assets/Fonts/JetBrainsMono-OFL.txt`).

| Font | Copyright | License |
|---|---|---|
| Barlow (Regular, Medium, SemiBold) | Copyright 2017 The Barlow Project Authors (https://github.com/jpt/barlow) | SIL Open Font License 1.1 |
| JetBrains Mono (Regular, Medium) | Copyright 2020 The JetBrains Mono Project Authors (https://github.com/JetBrains/JetBrainsMono) | SIL Open Font License 1.1 |

## NVIDIA Management Library (NVML)

`src/Helm.Sensors.Nvml` declares function signatures, constants and struct layouts taken from `nvml.h` and calls the
NVML library that ships with the user's NVIDIA driver (`nvml.dll` / `libnvidia-ml.so.1`). The header requires the
following disclaimer and notice in the user documentation and in the code comments:

```
Copyright 1993-2026 NVIDIA Corporation.  All rights reserved.

NOTICE TO USER:

This source code is subject to NVIDIA ownership rights under U.S. and
international Copyright laws.  Users and possessors of this source code
are hereby granted a nonexclusive, royalty-free license to use this code
in individual and commercial software.

NVIDIA MAKES NO REPRESENTATION ABOUT THE SUITABILITY OF THIS SOURCE
CODE FOR ANY PURPOSE.  IT IS PROVIDED "AS IS" WITHOUT EXPRESS OR
IMPLIED WARRANTY OF ANY KIND.  NVIDIA DISCLAIMS ALL WARRANTIES WITH
REGARD TO THIS SOURCE CODE, INCLUDING ALL IMPLIED WARRANTIES OF
MERCHANTABILITY, NONINFRINGEMENT, AND FITNESS FOR A PARTICULAR PURPOSE.
IN NO EVENT SHALL NVIDIA BE LIABLE FOR ANY SPECIAL, INDIRECT, INCIDENTAL,
OR CONSEQUENTIAL DAMAGES, OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS
OF USE, DATA OR PROFITS,  WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE
OR OTHER TORTIOUS ACTION,  ARISING OUT OF OR IN CONNECTION WITH THE USE
OR PERFORMANCE OF THIS SOURCE CODE.

U.S. Government End Users.   This source code is a "commercial item" as
that term is defined at  48 C.F.R. 2.101 (OCT 1995), consisting  of
"commercial computer  software"  and "commercial computer software
documentation" as such terms are  used in 48 C.F.R. 12.212 (SEPT 1995)
and is provided to the U.S. Government only as a commercial end item.
Consistent with 48 C.F.R.12.212 and 48 C.F.R. 227.7202-1 through
227.7202-4 (JUNE 1995), all U.S. Government End Users acquire the
source code with only those rights set forth herein.

Any use of this source code in individual and commercial software must
include, in the user documentation and internal comments to the code,
the above Disclaimer and U.S. Government End Users Notice.
```

## Linux AppImage wrapper (AppImage releases only)

Linux AppImage release artifacts (`HELM-x86_64.AppImage`) are packaged with `appimagetool` and embed
`AppImage/type2-runtime` (MIT), which statically links `squashfuse` (BSD-2-Clause) and `libfuse3` (LGPL-2.1).
Plain `helm-linux-x64.tar.gz` archives do not include the AppImage runtime.
