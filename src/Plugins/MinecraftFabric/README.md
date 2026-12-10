# BackThreadMC — Minecraft Dual-Screen Fabric Mod

Projects your **live Minecraft Inventory (27 main slots), 9 Hotbar slots, 4 Armor slots, Offhand, Durability bars, Health/Armor/Hunger/XP, XYZ Coordinates, Biome, Active Potions & Open Chests** directly onto your iPhone's **Companion** tab — **without pressing `E` on PC**.

## Interactive iPhone Controls
- **Tap Hotbar slot (`0..8`)**: Immediately selects that hotbar slot in-game.
- **Tap Backpack / Armor / Offhand slot**: Swaps that item straight into your active hotbar slot via `SlotActionType.SWAP` even while walking, mining, or fighting with inventory closed.
- **Long-press any slot**: Throws 1 item (`SlotActionType.THROW`).
- **Tap Open Container slot**: Quick-moves stack between chest and inventory (`SlotActionType.QUICK_MOVE`).

## Supported Versions & Artifacts
GitHub Actions builds ready-to-drop `.jar` files for both versions:
- `BackThreadMC-fabric-1.20.1-0.10.0.jar` (Minecraft `1.20.1` + Fabric Loader `>= 0.16.0` + Fabric API)
- `BackThreadMC-fabric-1.21.1-0.10.0.jar` (Minecraft `1.21.1` + Fabric Loader `>= 0.16.0` + Fabric API)

## Setup
1. Start **BackThread** on Windows (`BackThread.Daemon` + `BackThread.App`) or macOS (`BackThread.app`) and connect your iPhone.
2. Copy the `.jar` matching your Minecraft version into `.minecraft/mods/`.
3. Launch Minecraft Fabric — `BackThreadMC` automatically reads `X-BackThread-Token` from `%LOCALAPPDATA%\BackThread\surface-token.txt` (Windows) or `~/Library/Application Support/BackThread/surface-token.txt` (macOS) and pushes live state over `http://127.0.0.1:23456`.
