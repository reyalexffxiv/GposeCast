# Changelog

## 0.9.0.7

* Fixed the GPose actor import range to use slots 201-439 instead of the accidental 200-238 range.
* Imports can now continue beyond the previous 38-actor ceiling, subject to GPose object-table availability.

## 0.9.0.6

* Build fix for the experimental Brio-owned spawn path: unwrap Brio.Actor.SpawnExAsync inside the framework-thread task instead of returning the nested task.
* Added an experimental Brio-owned import path. When Brio IPC is available, Gpose Cast asks Brio to spawn the GPose actor, then copies the selected overworld actor onto that Brio-owned actor.
* This avoids leaving Brio with externally-created GPose actors during GPose teardown.
* Legacy GPoseActorEvent import remains as a fallback when Brio is not loaded.

## 0.9.0.3

* Temporarily removed fashion accessory support due to incompatibilities with sync/penumbra/glamourer plugins.
* Kept the optional anti-glowstick isolation cleanup from 0.9.0.1.

## 0.9.0.2

* Code cleanup and public UI polish.
* Removed the internal diagnostics toggle.
* No change to import, isolation, restore, or anti-glowstick behavior.

## 0.9.0.1

* Added an optional setting to clear lingering emote effects when isolating actors.
* When enabled, Gpose Cast uses a harmless local Dance animation refresh on hidden non-picked players to reduce lingering emote VFX, such as glowsticks.
* The cleanup only applies to actors hidden by Gpose Cast isolation.
* Picked actors, imported clones, and the local player are not affected.
* Restore, Clear, GPose exit, and plugin unload stop the cleanup and restore hidden actors normally.

## 0.9.0.0

* Added support for importing visible overworld actors into an active GPose scene.
* Added native linked-actor import support for players with umbrellas, wings, mounts, ornaments, companions, and similar attached actors.
* Preserved fashion accessories, mount relationships, and weapon visibility where possible.
* Hid original overworld source actors and their linked child actors after import to avoid visible duplicates.
* Added cleanup that restores hidden source actors and removes Gpose Cast-created temporary GPose actors on Restore, Clear, GPose exit, and plugin unload.
* Added isolation enforcement for late-arriving players, NPCs, mounts, minions, companions, and ornaments while isolation is active.
* Cleaned the normal UI and moved noisy diagnostics behind an explicit setting.
