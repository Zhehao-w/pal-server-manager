# PalServerManager

- Personal Windows x64 app, WinUI 3 and .NET 10. Keep Core UI-free. Direct iteration is fine. No PR required.
- Use disposable, explicit app, state and server roots for tests. Never touch real saves, credentials or host power controls. Keep runtime data out of Git.
- Discovery and first attach leave game files untouched. Import explicitly, verify copies and preserve external sources. Local canonical slots can be adopted in place.
- Block unsafe changes on unknown process state, ambiguous world identity, invalid profiles or pending recovery. Only stop processes owned by the current launch during rollback.
- Preserve unknown settings and save files, including *_dps.sav. Keep atomic writes, verified snapshots and recoverable transactions. Delete only inactive registered slots.
- For game updates, check official server docs and test affected flows. Distinguish synthetic checks from live Windows validation. Publish only when requested.
