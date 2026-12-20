# DRM fdinfo fixtures

Written by hand after the formats in the kernel's Documentation/gpu/drm-usage-stats.rst and the drivers'
show_fdinfo code (no such GPU is available to capture from): amdgpu before 6.11 (`drm-memory-*` in KiB, engines
with no use left out), amdgpu 6.11+ (`drm-total/shared/active/resident/purgeable-<region>`), i915 (`system0`,
`stolen-system0` regions, `drm-engine-capacity-video: 2`), xe (`drm-cycles-*` with `drm-total-cycles-*`), nouveau
(no DRM keys at all) and a non-DRM descriptor (eventfd).
