package com.backthread.mc;

import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.time.Duration;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Pure-JDK 21 bridge to BackThread's Local Companion Surface API (http://127.0.0.1:23456).
 * Reads the owner-only token from BackThread's AppData/Application Support folder and
 * pushes diff-checked HUD documents while long-polling tap/swap/throw events from iPhone.
 */
public final class BackThreadSurfaceBridge {
    public record SurfaceTapEvent(String widgetId, String action, int slotIndex, String payload) {}

    public interface EventConsumer {
        void onSurfaceEvent(SurfaceTapEvent event);
    }

    private static final String BASE_URL = System.getProperty("backthread.api.url", "http://127.0.0.1:23456");
    private final HttpClient http;
    private final AtomicReference<String> pendingJson = new AtomicReference<>();
    private final AtomicBoolean running = new AtomicBoolean(true);
    private volatile String lastSentJson = "";
    private volatile String cachedToken = "";
    private volatile long lastSeq = 0;

    public BackThreadSurfaceBridge(EventConsumer consumer) {
        this.http = HttpClient.newBuilder()
                .connectTimeout(Duration.ofSeconds(2))
                .build();

        Thread pushThread = new Thread(this::pushLoop, "BackThreadMC-Push");
        pushThread.setDaemon(true);
        pushThread.start();

        Thread pollThread = new Thread(() -> pollLoop(consumer), "BackThreadMC-Events");
        pollThread.setDaemon(true);
        pollThread.start();
    }

    public void enqueueSurfaceJson(String json) {
        if (json == null || json.isEmpty() || json.equals(lastSentJson)) {
            return;
        }
        pendingJson.set(json);
    }

    public void shutdown() {
        running.set(false);
    }

    private void pushLoop() {
        while (running.get()) {
            try {
                String doc = pendingJson.getAndSet(null);
                if (doc != null && !doc.equals(lastSentJson)) {
                    String tok = resolveToken();
                    if (!tok.isEmpty()) {
                        HttpRequest req = HttpRequest.newBuilder()
                                .uri(URI.create(BASE_URL + "/v1/surface/push"))
                                .timeout(Duration.ofSeconds(2))
                                .header("Content-Type", "application/json; charset=utf-8")
                                .header("X-BackThread-Token", tok)
                                .POST(HttpRequest.BodyPublishers.ofString(doc, StandardCharsets.UTF_8))
                                .build();
                        HttpResponse<Void> resp = http.send(req, HttpResponse.BodyHandlers.discarding());
                        if (resp.statusCode() == 200) {
                            lastSentJson = doc;
                        } else if (resp.statusCode() == 401) {
                            cachedToken = "";
                        }
                    }
                }
                Thread.sleep(60);
            } catch (InterruptedException ie) {
                Thread.currentThread().interrupt();
                break;
            } catch (Exception ignored) {
                sleepQuiet(400);
            }
        }
    }

    private void pollLoop(EventConsumer consumer) {
        while (running.get()) {
            try {
                String tok = resolveToken();
                if (tok.isEmpty()) {
                    sleepQuiet(1500);
                    continue;
                }
                HttpRequest req = HttpRequest.newBuilder()
                        .uri(URI.create(BASE_URL + "/v1/surface/events?since=" + lastSeq + "&waitMs=12000"))
                        .timeout(Duration.ofSeconds(16))
                        .header("X-BackThread-Token", tok)
                        .GET()
                        .build();
                HttpResponse<String> resp = http.send(req, HttpResponse.BodyHandlers.ofString(StandardCharsets.UTF_8));
                if (resp.statusCode() == 200 && resp.body() != null) {
                    parseAndDispatchEvents(resp.body(), consumer);
                } else if (resp.statusCode() == 401) {
                    cachedToken = "";
                    sleepQuiet(1000);
                } else {
                    sleepQuiet(500);
                }
            } catch (Exception ignored) {
                sleepQuiet(1000);
            }
        }
    }

    private String resolveToken() {
        if (!cachedToken.isEmpty()) return cachedToken;
        String envTok = System.getenv("BACKTHREAD_SURFACE_TOKEN");
        if (envTok != null && !envTok.trim().isEmpty()) {
            cachedToken = envTok.trim();
            return cachedToken;
        }
        List<Path> candidates = new ArrayList<>();
        String localAppData = System.getenv("LOCALAPPDATA");
        if (localAppData != null && !localAppData.isEmpty()) {
            candidates.add(Paths.get(localAppData, "BackThread", "surface-token.txt"));
        }
        String home = System.getProperty("user.home", "");
        if (!home.isEmpty()) {
            candidates.add(Paths.get(home, "Library", "Application Support", "BackThread", "surface-token.txt"));
            candidates.add(Paths.get(home, ".local", "share", "BackThread", "surface-token.txt"));
        }
        for (Path p : candidates) {
            try {
                if (Files.isRegularFile(p)) {
                    String val = Files.readString(p, StandardCharsets.UTF_8).trim();
                    if (val.length() >= 32) {
                        cachedToken = val;
                        return val;
                    }
                }
            } catch (Exception ignored) {
            }
        }
        return "";
    }

    private void parseAndDispatchEvents(String json, EventConsumer consumer) {
        Matcher seqM = Pattern.compile("\"seq\"\\s*:\\s*(\\d+)").matcher(json);
        if (seqM.find()) {
            try {
                lastSeq = Math.max(lastSeq, Long.parseLong(seqM.group(1)));
            } catch (NumberFormatException ignored) {
            }
        }
        int arrStart = json.indexOf("\"events\"");
        if (arrStart < 0) return;
        int openBracket = json.indexOf('[', arrStart);
        int closeBracket = json.lastIndexOf(']');
        if (openBracket < 0 || closeBracket <= openBracket) return;
        String arrayBody = json.substring(openBracket + 1, closeBracket).trim();
        if (arrayBody.isEmpty()) return;

        int depth = 0;
        int objStart = -1;
        for (int i = 0; i < arrayBody.length(); i++) {
            char c = arrayBody.charAt(i);
            if (c == '{') {
                if (depth == 0) objStart = i;
                depth++;
            } else if (c == '}') {
                depth--;
                if (depth == 0 && objStart >= 0) {
                    String obj = arrayBody.substring(objStart, i + 1);
                    String widgetId = extractString(obj, "widgetId", "");
                    String action = extractString(obj, "action", "tap");
                    int slotIdx = extractInt(obj, "slotIndex", -1);
                    String payload = extractString(obj, "payload", "");
                    if (!widgetId.isEmpty() || slotIdx >= 0) {
                        consumer.onSurfaceEvent(new SurfaceTapEvent(widgetId, action, slotIdx, payload));
                    }
                    objStart = -1;
                }
            }
        }
    }

    private static String extractString(String obj, String key, String fallback) {
        Matcher m = Pattern.compile("\"" + Pattern.quote(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"").matcher(obj);
        if (!m.find()) return fallback;
        return m.group(1).replace("\\\"", "\"").replace("\\\\", "\\");
    }

    private static int extractInt(String obj, String key, int fallback) {
        Matcher m = Pattern.compile("\"" + Pattern.quote(key) + "\"\\s*:\\s*(-?\\d+)").matcher(obj);
        if (!m.find()) return fallback;
        try {
            return Integer.parseInt(m.group(1));
        } catch (NumberFormatException e) {
            return fallback;
        }
    }

    public static String escapeJson(String s) {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder(s.length() + 8);
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"' -> sb.append("\\\"");
                case '\\' -> sb.append("\\\\");
                case '\n' -> sb.append("\\n");
                case '\r' -> sb.append("\\r");
                case '\t' -> sb.append("\\t");
                default -> {
                    if (c < 0x20) sb.append(String.format(Locale.ROOT, "\\u%04x", (int) c));
                    else sb.append(c);
                }
            }
        }
        return sb.toString();
    }

    public static String colorForItem(String itemId) {
        if (itemId == null || itemId.isEmpty()) return "#1C1C1E";
        String id = itemId.toLowerCase(Locale.ROOT);
        if (id.contains("netherite")) return "#3A3138";
        if (id.contains("diamond")) return "#1F6E75";
        if (id.contains("gold") || id.contains("totem") || id.contains("enchanted")) return "#8A6D1B";
        if (id.contains("iron")) return "#5C636B";
        if (id.contains("emerald")) return "#1E7A45";
        if (id.contains("redstone") || id.contains("tnt") || id.contains("apple") || id.contains("beef") || id.contains("potion")) return "#7A2A2E";
        if (id.contains("ender") || id.contains("obsidian") || id.contains("amethyst")) return "#4C3175";
        if (id.contains("log") || id.contains("planks") || id.contains("wood") || id.contains("stick") || id.contains("bow")) return "#66492B";
        if (id.contains("stone") || id.contains("cobble") || id.contains("deepslate")) return "#45484F";
        return "#2C3542";
    }

    private static void sleepQuiet(long ms) {
        try {
            Thread.sleep(ms);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
    }
}
