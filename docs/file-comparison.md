# Remote comparison for WriteFile

Gantry can compare an ordinary `WriteFile` payload of at least 512 KiB with a SHA-256 digest calculated on a Linux SSH target. A matching digest skips the download. Gantry still checks requested access settings and compares the file again during apply.

A plan downloads the current file after a digest mismatch when the plan displays a summary or diff. This preserves text and binary classification, truncation, and redaction. An apply can act on a mismatch without downloading the current file. It still stages the new bytes, runs any configured validator, and checks access and backups through the existing publication path.

Linux SSH checks that the target is a regular file, opens the final path component without following a symbolic link, and checks for metadata changes during the read. The digest probe uses Bash and the target's `dd`, `sha256sum`, and `stat`. Gantry falls back to a normal read if the utilities fail, the response is malformed, or the file metadata changes during the probe. A missing file is a separate result. `IRemoteFileDigestSession` lets other transports opt in. Small writes, transforms, secret HMAC comparison, and transports without digest support use their existing read paths.

## Simulated transfer

`RemoteFileComparisonTests.UnchangedApplyChecksBothPhasesAndTransfersOnlyDigests` counts comparison response payloads for an unchanged 8 MiB file through apply, which runs a preflight plan and an apply pass.

| Comparison | Responses | File bytes returned | Digest bytes returned |
| --- | ---: | ---: | ---: |
| Full read | 2 | 16,777,216 | 0 |
| Remote SHA-256 | 2 | 0 | 128 |

The simulated payload savings exceed 99.999%. The counts exclude SSH framing, compression, and command text. Linux SSH also base64-encodes full reads, so one 8 MiB file produces 11,184,812 bytes of base64 before framing. The digest path still reads the file on the target and spends CPU time hashing it on both ends. A changed file in a plan can cost one additional round trip and a target-side hash before the full read.

## Small files and batching

Gantry reads small files directly. The payload savings are smaller, and a digest mismatch can require both a digest request and a read. Batching could help when a pipeline compares many independent small files. At a simulated 20 ms per sequential request, 100 requests spend 2 seconds on round trips per phase. Five batches of 20 would spend 100 ms before file reads and processing time.

Gantry currently compares each file where its operation executes. Batching would require identifying independent paths without reading ahead of prior operations that can change file contents, access, or the branch that executes. It would also need to preserve per-file errors and cancellation. The current optimization keeps operation order and reduces the bytes returned for large files.
