# Release checklist

1. Build from a clean, tagged commit with the pinned .NET SDK version.
2. Run the engine probe on AVX2-only and AVX-512-capable systems.
3. Complete the standard campaign on the supported Intel and AMD validation set.
4. Publish the standard compressed, self-contained `win-x64` single file.
5. Sign the executable and installer with the product's Authenticode certificate.
6. Submit the signed release to Microsoft for malware-analysis review if reputation
   systems produce a false positive.
7. Publish SHA-256 checksums and release notes from the same CI run.
8. Verify installation, upgrade, uninstall, and offline launch on a clean Windows VM.

Never commit a signing certificate or private key. Production signing belongs in
protected CI secret storage or a hardware-backed signing service.
