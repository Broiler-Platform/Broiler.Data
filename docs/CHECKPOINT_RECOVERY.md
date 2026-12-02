# Checkpoint recovery

The main pathname is the sole authority. Recovery never promotes or falls back to a checkpoint candidate. The single-file container places generation identity, embedded snapshot digest, sequence cut, and post-cut frames within that authority. Recovery validates the main file and requires every full frame to follow the declared cut in exact order. File timestamps play no role.

| Observation | Recovery outcome |
|---|---|
| Main is V1 snapshot | Open as V1 or explicitly provision a C1 journal. |
| Main is valid C1 or C2, candidate absent or present | Open the main file and replay its valid suffix. The sibling is unpublished. |
| Process stops before install | Original generation and acknowledged frames remain authoritative. |
| Process stops after install, including before writer handoff | New generation recovers the image through C. Its suffix begins at C+1. |
| Replace throws, main header matches old identity and original length | Reattach the old writer at its already verified EOF and report the maintenance failure. |
| Replace throws, main matches the verified candidate identity and length | Accept publication and attach the candidate writer. |
| Replace throws, identity or append attachment remains uncertain | Require close and reopen before further operations. |
| Main missing with a reserved candidate present | Fail open and keep the candidate for diagnosis. |
| Main has unsupported format, corrupt header or corrupt base | Fail open and keep the files untouched. |
| Main has a foreign, duplicate, skipped or corrupt complete frame | Fail open. |
| Main has a plausible incomplete EOF frame | Apply the existing C1 valid-prefix repair and flush it. |

Pre-publication write and flush failures preserve the old generation and leave the live store usable. A post-publication hook failure can coexist with a successful checkpoint. The logical committed state through C has the same contents on either side of the cut.

## Tested model and platform boundary

The crash child pauses while holding the database lease and is killed by the parent. Hooks surround creation, partial snapshot writing, file flush, candidate verification, replacement, handoff and cleanup. The replacement call is bracketed at its entry and exit. A deterministic test cannot suspend the filesystem halfway through its rename operation. Replacement exceptions before and after the namespace change exercise both reconciliation paths.

The implementation relies on replacing one sibling name on the same local filesystem and moving an open candidate that permits delete sharing. The old writer closes first because an open destination can block replacement on Windows. The open candidate handle removes a fallible reopen from the normal post-install path. The stable lease continues across the closed-original interval. Test evidence is Windows local filesystem process termination. No test establishes general support for network shares or cross-volume copying. The file flush covers intermediate file buffers. There is no parent-directory flush or proof of OS-crash or power-loss durability. External deletion, edits and restoring a stale backup outside the lease are outside the protocol. A complete suffix removed by a third party at frame boundaries can still evade detection. [Windows file move contract](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw) · [File flush documentation](https://learn.microsoft.com/en-us/dotnet/api/system.io.filestream.flush?view=net-10.0)
