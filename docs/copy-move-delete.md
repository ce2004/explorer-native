# Copying, moving, deleting

Part of the Explorer Native notes for Claude; CLAUDE.md says when to read this file.

## Copying, moving, deleting

- Robocopy and the managed engine both overwrite, so apply the conflict policy before either runs. "Ask" is resolved by the window once per paste, on top-level names. Engines report `ConflictOutcomes` with names.
- Resolve name collisions before the recursion check. Within one paste, names given out are reserved.
- Plans include folders (empty ones survive). Move junctions as links. A same-volume move is a rename. Walks skip links, not reparse points. A copy leaves links inside folders out (robocopy /XJ counts them as nothing), so the planning walk counts them and the outcome says so (`TransferResult.LinksLeftOut`, `TransferRules.LinksLeftOutSaid`, 7.5.5); a move takes them along.
- Robocopy: short retries locally, long on shares. `/UNILOG` for names, `/MT` always. Call `WaitForExit()` after `WaitForExitAsync`. Robocopy skips files with matching size and mtime.
- On cancel, `RemoveHalfWritten` runs on a worker. It never touches pre-existing files, and `LooksComplete` decides what is finished (name, size, date and tail alone were all wrong).
- What was deleted is found by looking, with `ShellDelete.IsGone`, never `!File.Exists`: a USB drive pulled out or a share that dropped answers "not there" for everything, and all of it was announced as deleted (and the other end of a synced folder trashed). Gone means Windows says there is no such thing and its drive still answers; anything else is an error to report.
- Recycle with FOF_WANTNUKEWARNING. Replace by writing beside the target and swapping. A clipboard retry rewinds DropEffect.
- 7.5.1: a file whose name starts with "-" goes to the managed engine (`RoboCopyEngine`), since robocopy reads it as a switch and the whole batch fails. `CopyFileAsync` opens a copy's source sharing write and delete, so a file still being written can be copied; a move keeps `FileShare.Read`.
- 7.5.6: the managed engine gives a folder it makes the source folder's attributes (`CopyAttributes`, the same `KeptAttributes` as files), as robocopy's default /DCOPY:DA does. A folder already there keeps its own. Windows refuses to delete an empty read-only folder, so `DeleteDeepestFirst` clears that first. Folder dates are kept by neither engine, except robocopy from the Drive letter.
