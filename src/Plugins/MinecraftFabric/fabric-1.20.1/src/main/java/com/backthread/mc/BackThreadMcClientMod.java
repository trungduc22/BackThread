package com.backthread.mc;

import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.client.event.lifecycle.v1.ClientTickEvents;
import net.minecraft.client.MinecraftClient;
import net.minecraft.client.network.ClientPlayerEntity;
import net.minecraft.entity.effect.StatusEffectInstance;
import net.minecraft.entity.player.PlayerInventory;
import net.minecraft.item.ItemStack;
import net.minecraft.registry.Registries;
import net.minecraft.screen.ScreenHandler;
import net.minecraft.screen.slot.Slot;
import net.minecraft.screen.slot.SlotActionType;

import java.util.Locale;

public final class BackThreadMcClientMod implements ClientModInitializer {
    private BackThreadSurfaceBridge bridge;
    private int tickCounter = 0;

    @Override
    public void onInitializeClient() {
        bridge = new BackThreadSurfaceBridge(this::handleRemoteSurfaceEvent);
        ClientTickEvents.END_CLIENT_TICK.register(client -> {
            if (client.player == null) return;
            tickCounter++;
            if ((tickCounter & 1) == 0) { // 10 Hz push when changed
                bridge.enqueueSurfaceJson(buildSurfaceJson(client, client.player));
            }
        });
    }

    private void handleRemoteSurfaceEvent(BackThreadSurfaceBridge.SurfaceTapEvent ev) {
        MinecraftClient client = MinecraftClient.getInstance();
        client.execute(() -> {
            ClientPlayerEntity player = client.player;
            if (player == null || client.interactionManager == null) return;

            int slot = ev.slotIndex();
            boolean longPress = "slot_long_press".equals(ev.action());
            PlayerInventory inv = player.getInventory();

            if ("mc_container".equals(ev.widgetId()) && player.currentScreenHandler != player.playerScreenHandler) {
                if (slot >= 0 && slot < player.currentScreenHandler.slots.size()) {
                    client.interactionManager.clickSlot(
                            player.currentScreenHandler.syncId,
                            slot,
                            0,
                            longPress ? SlotActionType.THROW : SlotActionType.QUICK_MOVE,
                            player);
                }
                return;
            }

            if (slot >= 0 && slot <= 8 && !longPress) {
                inv.selectedSlot = slot;
                return;
            }

            int handlerSlot = mapInventoryIndexToPlayerHandlerSlot(slot);
            if (handlerSlot < 0) return;

            if (longPress) {
                client.interactionManager.clickSlot(player.playerScreenHandler.syncId, handlerSlot, 0, SlotActionType.THROW, player);
            } else {
                client.interactionManager.clickSlot(player.playerScreenHandler.syncId, handlerSlot, inv.selectedSlot, SlotActionType.SWAP, player);
            }
        });
    }

    private static int mapInventoryIndexToPlayerHandlerSlot(int invIndex) {
        if (invIndex >= 9 && invIndex <= 35) return invIndex; // Main inventory
        if (invIndex >= 0 && invIndex <= 8) return 36 + invIndex; // Hotbar
        if (invIndex == 39) return 5;  // Helmet
        if (invIndex == 38) return 6;  // Chestplate
        if (invIndex == 37) return 7;  // Leggings
        if (invIndex == 36) return 8;  // Boots
        if (invIndex == 40) return 45; // Offhand
        return -1;
    }

    private String buildSurfaceJson(MinecraftClient client, ClientPlayerEntity player) {
        PlayerInventory inv = player.getInventory();
        String biome = player.getWorld().getBiome(player.getBlockPos())
                .getKey().map(k -> k.getValue().getPath()).orElse("plains");
        String facing = player.getHorizontalFacing().asString().toUpperCase(Locale.ROOT);

        StringBuilder effectsSb = new StringBuilder();
        for (StatusEffectInstance eff : player.getStatusEffects()) {
            if (effectsSb.length() > 0) effectsSb.append(", ");
            effectsSb.append(eff.getEffectType().getName().getString())
                    .append(" (").append(eff.getDuration() / 20).append("s)");
        }
        String subtitle = String.format(Locale.ROOT, "XYZ %.0f %.0f %.0f (%s) · %s%s",
                player.getX(), player.getY(), player.getZ(), facing, biome,
                effectsSb.length() > 0 ? " · " + effectsSb : "");

        StringBuilder sb = new StringBuilder(8192);
        sb.append("{\"profileId\":\"minecraft\",\"title\":\"Minecraft Dual-Screen HUD\",\"subtitle\":\"")
                .append(BackThreadSurfaceBridge.escapeJson(subtitle))
                .append("\",\"source\":\"backthread.minecraft\",\"revision\":").append(tickCounter)
                .append(",\"columns\":9,\"widgets\":[");

        appendGauge(sb, "mc_hp", "Health", "HP", player.getHealth(), player.getMaxHealth(), "#FF453A", false);
        appendGauge(sb, "mc_food", "Hunger & XP L" + player.experienceLevel, "", player.getHungerManager().getFoodLevel(), 20.0, "#FF9F0A", true);
        if (player.getArmor() > 0) {
            appendGauge(sb, "mc_armor", "Armor", "", player.getArmor(), 20.0, "#64D2FF", true);
        }

        // Armor + Offhand bar (slots 39, 38, 37, 36, 40)
        sb.append(",{\"id\":\"mc_equip\",\"type\":\"slot_grid\",\"label\":\"Armor & Offhand\",\"slots\":[");
        int[] equipSlots = {39, 38, 37, 36, 40};
        for (int i = 0; i < equipSlots.length; i++) {
            appendSlot(sb, equipSlots[i], inv.getStack(equipSlots[i]), false, i > 0);
        }
        sb.append("]}");

        // Open Chest / Container grid if a container screen is open
        ScreenHandler cur = player.currentScreenHandler;
        if (cur != null && cur != player.playerScreenHandler) {
            sb.append(",{\"id\":\"mc_container\",\"type\":\"slot_grid\",\"label\":\"Open Container (Tap to Move)\",\"slots\":[");
            boolean first = true;
            for (Slot s : cur.slots) {
                if (s.inventory == inv) continue;
                appendSlot(sb, s.id, s.getStack(), false, !first);
                first = false;
            }
            sb.append("]}");
        }

        // 27 Main Inventory slots (9..35) - Always synced without pressing E!
        sb.append(",{\"id\":\"mc_inv\",\"type\":\"slot_grid\",\"label\":\"Backpack Inventory (Tap = Swap w/ Hotbar)\",\"slots\":[");
        for (int s = 9; s <= 35; s++) {
            appendSlot(sb, s, inv.getStack(s), false, s > 9);
        }
        sb.append("]}");

        // 9 Hotbar slots (0..8)
        sb.append(",{\"id\":\"mc_hotbar\",\"type\":\"slot_grid\",\"label\":\"Hotbar (Tap to Select)\",\"slots\":[");
        for (int s = 0; s <= 8; s++) {
            appendSlot(sb, s, inv.getStack(s), inv.selectedSlot == s, s > 0);
        }
        sb.append("]}]}");

        return sb.toString();
    }

    private static void appendGauge(StringBuilder sb, String id, String label, String unit, double val, double max, String color, boolean comma) {
        if (comma) sb.append(',');
        sb.append("{\"id\":\"").append(id).append("\",\"type\":\"gauge\",\"label\":\"")
                .append(BackThreadSurfaceBridge.escapeJson(label))
                .append("\",\"unit\":\"").append(unit).append("\",\"value\":")
                .append(String.format(Locale.ROOT, "%.1f", val))
                .append(",\"maxValue\":").append(String.format(Locale.ROOT, "%.1f", Math.max(1.0, max)))
                .append(",\"colorHex\":\"").append(color).append("\"}");
    }

    private static void appendSlot(StringBuilder sb, int slotIndex, ItemStack stack, boolean selected, boolean comma) {
        if (comma) sb.append(',');
        if (stack == null || stack.isEmpty()) {
            sb.append("{\"slotIndex\":").append(slotIndex).append(",\"selected\":").append(selected).append('}');
            return;
        }
        String itemId = Registries.ITEM.getId(stack.getItem()).toString();
        String name = stack.getName().getString();
        int dmg = stack.isDamageable() ? stack.getDamage() : 0;
        int maxDmg = stack.isDamageable() ? stack.getMaxDamage() : 0;
        sb.append("{\"slotIndex\":").append(slotIndex)
                .append(",\"itemId\":\"").append(BackThreadSurfaceBridge.escapeJson(itemId))
                .append("\",\"name\":\"").append(BackThreadSurfaceBridge.escapeJson(name))
                .append("\",\"count\":").append(stack.getCount())
                .append(",\"durability\":").append(dmg)
                .append(",\"maxDurability\":").append(maxDmg)
                .append(",\"colorHex\":\"").append(BackThreadSurfaceBridge.colorForItem(itemId))
                .append("\",\"selected\":").append(selected)
                .append(",\"enchanted\":").append(stack.hasEnchantments())
                .append('}');
    }
}
