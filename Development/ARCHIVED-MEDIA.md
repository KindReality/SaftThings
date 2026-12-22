# Seasonal media archive

Halloween videos, pictures and sound effects have been set aside on Alpha at `D:\Halloween`. The live Controller libraries retain the household announcement assets. The checksum manifest lists files verified in the archive, including any distinct versions of the same relative path. Media binaries are outside Git.

On Beta or another host, stop Controller and Experience, pull the latest source, and run this from the SaftThings repository under the account that runs both applications:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Development\Remove-ArchivedHalloweenMedia.ps1
```

The command checks the two local SaftThings Media folders and removes copies matching the verified archive by path, size and UTC modification time, with SHA-256 verification for metadata discrepancies. It retains unmatched files, including household announcements. For a different Windows profile, pass its exact Controller and Experience Media folders using `-MediaRoots`. Deploy the updated Controller before restarting the applications. Automatic Controller peer media copying is disabled by default while peer discovery remains available.

To restore seasonal media later, copy the desired files from the archive into the active Controller Media folder and explicitly enable `PeerDiscovery.MediaSyncEnabled` on Controllers that should receive the library.
