# Snap.HPatch stream adapter

Adapted from the supplied Starward/src/Starward.Setup/Snap.HPatch sources.
Original upstream: https://github.com/Scighost/Starward
Native implementation: https://github.com/DGP-Studio/Snap.HPatch

The accompanying LICENSE is copied from Starward. The native dependency is
restored via PackageDownload (Starward.NativeLib 0.3.1); its .NET 9 managed facade
is not referenced by this .NET 8 application.

Local changes: namespace/import adaptation, ZstdSharp decompressor, architecture
resolver, callback exception handling, bounded stream access, slice buffer
offset correction, expected output size validation. SophonPatchService wraps
streams to propagate cancellation and verifies old/patch/new file checksums.
