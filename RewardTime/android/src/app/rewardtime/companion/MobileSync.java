package app.rewardtime.companion;

import android.content.Context;
import android.content.SharedPreferences;
import android.net.Uri;
import android.util.Base64;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.Arrays;
import java.util.UUID;
import java.util.regex.Pattern;
import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;
import org.json.JSONArray;
import org.json.JSONObject;

final class MobileSync {
    private static final Object STORE = new Object();
    private static final Pattern ID = Pattern.compile("[0-9a-f]{32}");
    private static final long MINUTE = 60_000;
    private static final String ACCOUNT_CONTEXT = "AICT mobile account v1";
    private static final String REQUEST_CONTEXT = "AICT mobile request v1";
    final OneDrive drive;
    private final PrivateState state;
    private final SharedPreferences prefs;

    MobileSync(Context context) {
        state = new PrivateState(context);
        prefs = state.prefs;
        drive = new OneDrive(state);
    }

    boolean paired() { return prefs.contains("pairing"); }
    boolean signedIn() { return prefs.contains("session"); }
    boolean pending() { return prefs.contains("order"); }
    boolean ready() { return prefs.contains("ticket"); }
    long lastUse() { return prefs.getLong("last_use", 0); }
    String receiptMessage() { return prefs.getString("receipt_message", ""); }

    void pair(String code) throws Exception {
        code = code.trim();
        Pairing pairing = new Pairing(code);
        synchronized (STORE) {
            if (pending() || ready()) throw new IllegalStateException("请先处理当前申请或使用已兑换的额度");
            if (paired() && new Pairing(state.secret("pairing")).sameAccount(pairing)) {
                state.saveSecret("pairing", code);
                return;
            }
            PrivateState.save(prefs.edit().remove("frame").remove("used").remove("device")
                .remove("receipt_message").remove("last_use").remove("last_upload"));
            state.saveSecret("pairing", code);
        }
    }

    void order() throws Exception {
        synchronized (STORE) {
            if (!paired() || !signedIn()) throw new IllegalStateException("请先完成手机配对和 OneDrive 登录");
            if (pending()) return;
            if (ready()) throw new IllegalStateException("请先在 Curbox 使用已兑换的额度");
            long now = System.currentTimeMillis();
            if (now < lastUse() + 10 * MINUTE) throw new IllegalStateException("请等当前奖励时段结束后再兑换");
            Pairing pairing = new Pairing(state.secret("pairing"));
            String device = prefs.getString("device", newId());
            JSONObject data = new JSONObject().put("version", 1).put("id", newId()).put("device", device)
                .put("primary", pairing.primary).put("created", now).put("used", prefs.getString("used", ""));
            PrivateState.save(prefs.edit().putString("device", device).putString("order", data.toString())
                .remove("receipt_message").remove("last_upload"));
        }
    }

    void consume() {
        synchronized (STORE) {
            String ticket = prefs.getString("ticket", "");
            if (ticket.isEmpty()) throw new IllegalStateException("手机还没有收到可用额度");
            PrivateState.save(prefs.edit().putString("used", ticket).putLong("last_use", System.currentTimeMillis())
                .putString("receipt_message", "已在 Curbox 使用 10 分钟额度").remove("ticket"));
        }
    }

    JSONObject cached() throws Exception {
        String data = prefs.getString("frame", "");
        return data.isEmpty() ? null : new JSONObject(data);
    }

    void refresh() throws Exception {
        Pairing pairing = new Pairing(state.secret("pairing"));
        String order = prefs.getString("order", "");
        String device = prefs.getString("device", "");
        long now = System.currentTimeMillis();
        byte[] file = drive.read(pairing.path("mobile-account-" + pairing.primary));
        if (file == null) throw new IllegalStateException("等待主电脑发布余额，请检查主电脑版本和 OneDrive 同步");
        JSONObject frame = new JSONObject(unpack(pairing.key, ACCOUNT_CONTEXT, file));
        JSONObject old = cached();
        if (frame.getInt("version") != 1 || !pairing.primary.equals(frame.getString("primary"))
                || frame.getLong("at") <= 0 || frame.getLong("at") > System.currentTimeMillis() + 2 * MINUTE) {
            throw new IllegalStateException("无法验证主设备的同步记录");
        }
        JSONObject result = frame.getJSONObject("results").optJSONObject(device);
        boolean finished = !order.isEmpty() && result != null
            && new JSONObject(order).getString("id").equals(result.getString("id"));
        if (old == null || frame.getLong("at") > old.getLong("at")) accept(frame, order, finished ? result : null);
        if (!order.isEmpty() && !finished && now - prefs.getLong("last_upload", 0) >= 2 * MINUTE) {
            // Verify the encrypted account in this OneDrive before writing to the selected account.
            drive.write(pairing.path("mobile-request-" + device), pack(pairing.key, REQUEST_CONTEXT, order));
            PrivateState.save(prefs.edit().putLong("last_upload", now));
        }
    }

    private void accept(JSONObject frame, String order, JSONObject result) throws Exception {
        synchronized (STORE) {
            SharedPreferences.Editor update = prefs.edit().putString("frame", frame.toString());
            if (result != null && order.equals(prefs.getString("order", ""))) {
                if (result.has("error")) {
                    update.putString("receipt_message", result.getString("error"));
                } else {
                    String ticket = result.getString("ticket");
                    if (!ID.matcher(ticket).matches() || ticket.equals(prefs.getString("used", ""))) {
                        throw new IllegalStateException("主设备返回的兑换凭证无效");
                    }
                    update.putString("ticket", ticket).putString("receipt_message", "主电脑已确认，10 分钟额度可在 Curbox 使用");
                }
                update.remove("order").remove("last_upload");
            }
            PrivateState.save(update);
        }
    }

    private static String newId() { return UUID.randomUUID().toString().replace("-", ""); }

    static byte[] pack(byte[] key, String context, String plain) throws Exception {
        byte[] nonce = new byte[12];
        new SecureRandom().nextBytes(nonce);
        Cipher cipher = cipher(Cipher.ENCRYPT_MODE, key, context, nonce);
        byte[] sealed = cipher.doFinal(plain.getBytes(StandardCharsets.UTF_8));
        int tag = sealed.length - 16;
        byte[] packed = Arrays.copyOf(nonce, 12 + sealed.length);
        System.arraycopy(sealed, tag, packed, 12, 16);
        System.arraycopy(sealed, 0, packed, 28, tag);
        return packed;
    }

    static String unpack(byte[] key, String context, byte[] packed) throws Exception {
        if (packed.length <= 28) throw new IllegalStateException("同步记录不完整");
        Cipher cipher = cipher(Cipher.DECRYPT_MODE, key, context, Arrays.copyOf(packed, 12));
        byte[] sealed = new byte[packed.length - 12];
        System.arraycopy(packed, 28, sealed, 0, packed.length - 28);
        System.arraycopy(packed, 12, sealed, packed.length - 28, 16);
        return new String(cipher.doFinal(sealed), StandardCharsets.UTF_8);
    }

    private static Cipher cipher(int mode, byte[] key, String context, byte[] nonce) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(mode, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, nonce));
        cipher.updateAAD(context.getBytes(StandardCharsets.UTF_8));
        return cipher;
    }

    private static final class Pairing {
        final String drivePath;
        final String prefix;
        final String primary;
        final byte[] key;

        Pairing(String code) throws Exception {
            try {
                JSONObject data = new JSONObject(new String(Base64.decode(code, Base64.URL_SAFE), StandardCharsets.UTF_8));
                prefix = data.getString("prefix");
                primary = data.getString("primary");
                key = Base64.decode(data.getString("key"), Base64.DEFAULT);
                if (data.getInt("version") != 1 || !prefix.matches("aict-[0-9a-f]{24}-")
                        || !ID.matcher(primary).matches() || key.length != 32) throw new IllegalArgumentException();
                StringBuilder path = new StringBuilder();
                JSONArray folder = data.getJSONArray("folder");
                for (int i = 0; i < folder.length(); i++) {
                    String name = folder.getString(i);
                    if (name.isEmpty() || ".".equals(name) || "..".equals(name) || name.contains("/") || name.contains("\\")) {
                        throw new IllegalArgumentException();
                    }
                    path.append(Uri.encode(name)).append('/');
                }
                drivePath = path.toString();
            } catch (Exception error) {
                throw new IllegalArgumentException("无法读取配对文件，请从主电脑重新导出");
            }
        }

        String path(String name) { return drivePath + prefix + name + ".bin"; }

        boolean sameAccount(Pairing other) {
            return primary.equals(other.primary) && prefix.equals(other.prefix) && Arrays.equals(key, other.key);
        }
    }
}
