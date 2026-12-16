package app.rewardtime.companion;

import android.net.Uri;
import android.util.Base64;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import javax.net.ssl.HttpsURLConnection;
import org.json.JSONObject;

final class OneDrive {
    static final String REDIRECT = "app.rewardtime.companion://oauth/onedrive";
    private static final String LOGIN = "https://login.microsoftonline.com/common/oauth2/v2.0/";
    private static final String GRAPH = "https://graph.microsoft.com/v1.0/me/drive/root:/";
    private static final String SCOPE = "offline_access https://graph.microsoft.com/Files.ReadWrite";
    private static final int LIMIT = 65536;
    private static final long MINUTE = 60_000;
    private static String access = "";
    private static long expires;
    private static long retryAfter;
    private final PrivateState state;

    OneDrive(PrivateState state) { this.state = state; }

    synchronized Uri authorize(String clientId) throws Exception {
        if (!clientId.matches("[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}")) {
            throw new IllegalArgumentException("请输入 Microsoft 应用程序（客户端）ID");
        }
        String verifier = random();
        String nonce = random();
        state.saveSecret("oauth", new JSONObject().put("verifier", verifier).put("state", nonce)
            .put("client", clientId).put("at", System.currentTimeMillis()).toString());
        String challenge = urlBase64(MessageDigest.getInstance("SHA-256").digest(bytes(verifier)));
        return Uri.parse(LOGIN + "authorize").buildUpon().appendQueryParameter("client_id", clientId)
            .appendQueryParameter("redirect_uri", REDIRECT).appendQueryParameter("response_type", "code")
            .appendQueryParameter("scope", SCOPE).appendQueryParameter("state", nonce)
            .appendQueryParameter("prompt", "select_account").appendQueryParameter("code_challenge", challenge)
            .appendQueryParameter("code_challenge_method", "S256").build();
    }

    synchronized void finishAuthorization(Uri uri) throws Exception {
        if (!REDIRECT.equals(uri.buildUpon().clearQuery().fragment(null).build().toString())) {
            throw new IllegalStateException("Microsoft 登录回调无效");
        }
        String saved = state.secret("oauth");
        if (saved.isEmpty()) throw new IllegalStateException("请重新发起 Microsoft 登录");
        JSONObject flow = new JSONObject(saved);
        if (!flow.getString("state").equals(uri.getQueryParameter("state"))
                || System.currentTimeMillis() - flow.getLong("at") > 10 * MINUTE) {
            throw new IllegalStateException("Microsoft 登录已超时，请重新连接");
        }
        PrivateState.save(state.prefs.edit().remove("oauth"));
        String code = uri.getQueryParameter("code");
        if (code == null || code.isEmpty()) throw new IllegalStateException("Microsoft 登录或 OneDrive 授权未完成");
        String client = flow.getString("client");
        exchange(client, "authorization_code", "code", code, "", flow.getString("verifier"));
    }

    byte[] read(String path) throws Exception {
        Reply reply = graph(path, null);
        if (reply.status == 404) return null;
        if (reply.status != 200) throw graphError(reply.status);
        return reply.body;
    }

    void write(String path, byte[] data) throws Exception {
        Reply reply = graph(path, data);
        if (reply.status != 200 && reply.status != 201) throw graphError(reply.status);
    }

    private Reply graph(String path, byte[] data) throws Exception {
        if (System.currentTimeMillis() < retryAfter) throw graphError(429);
        String method = data == null ? "GET" : "PUT";
        String url = GRAPH + path + ":/content";
        Reply reply = request(url, method, accessToken(false), "application/octet-stream", data);
        if (reply.status == 401) reply = request(url, method, accessToken(true), "application/octet-stream", data);
        if (data == null && reply.status == 302 && reply.redirect != null) {
            // Graph returns a short-lived download URL. Never forward the OAuth token to it.
            reply = request(reply.redirect, "GET", null, null, null);
        }
        if (reply.status == 429 || reply.status == 503) {
            retryAfter = System.currentTimeMillis() + 1000L * Math.max(12, Math.min(reply.retrySeconds, 600));
        }
        return reply;
    }

    private String accessToken(boolean refresh) throws Exception {
        if (!refresh && System.currentTimeMillis() < expires - MINUTE) return access;
        String saved = state.secret("session");
        if (saved.isEmpty()) throw graphError(401);
        JSONObject session = new JSONObject(saved);
        exchange(session.getString("client"), "refresh_token", "refresh_token", session.getString("refresh"),
            session.getString("refresh"), null);
        return access;
    }

    private void exchange(String client, String grant, String field, String value, String oldRefresh, String verifier) throws Exception {
        String form = "client_id=" + Uri.encode(client) + "&scope=" + Uri.encode(SCOPE) + "&grant_type=" + grant
            + "&" + field + "=" + Uri.encode(value);
        if (verifier != null) form += "&redirect_uri=" + Uri.encode(REDIRECT) + "&code_verifier=" + Uri.encode(verifier);
        Reply reply = request(LOGIN + "token", "POST", null, "application/x-www-form-urlencoded", bytes(form));
        if (reply.status != 200) {
            if (reply.status == 400 || reply.status == 401) throw graphError(401);
            throw graphError(reply.status);
        }
        JSONObject token = new JSONObject(new String(reply.body, StandardCharsets.UTF_8));
        String next = token.getString("access_token");
        String refresh = token.optString("refresh_token", oldRefresh);
        if (next.isEmpty() || refresh.isEmpty()) throw graphError(401);
        state.saveSecret("session", new JSONObject().put("client", client).put("refresh", refresh).toString());
        access = next;
        expires = System.currentTimeMillis() + 1000L * Math.min(86_400, token.getInt("expires_in"));
        retryAfter = 0;
    }

    private static Reply request(String address, String method, String token, String type, byte[] data) throws Exception {
        URL url = new URL(address);
        if (!"https".equals(url.getProtocol()) || url.getUserInfo() != null || url.getHost().isEmpty()) {
            throw new IllegalStateException("OneDrive 返回了无效的文件地址");
        }
        HttpsURLConnection connection = (HttpsURLConnection) url.openConnection();
        connection.setRequestMethod(method);
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(5000);
        connection.setReadTimeout(7000);
        if (token != null) connection.setRequestProperty("Authorization", "Bearer " + token);
        try {
            if (data != null) {
                connection.setRequestProperty("Content-Type", type);
                connection.setDoOutput(true);
                connection.setFixedLengthStreamingMode(data.length);
                try (OutputStream output = connection.getOutputStream()) { output.write(data); }
            }
            int status = connection.getResponseCode();
            byte[] body = new byte[0];
            if (status == 200 || status == 201) {
                try (InputStream input = connection.getInputStream()) { body = readLimited(input, LIMIT); }
            }
            String delay = connection.getHeaderField("Retry-After");
            int retry = delay != null && delay.matches("[0-9]{1,5}") ? Integer.parseInt(delay) : 30;
            return new Reply(status, body, connection.getHeaderField("Location"), retry);
        } finally {
            connection.disconnect();
        }
    }

    static byte[] readLimited(InputStream input, int limit) throws Exception {
        ByteArrayOutputStream output = new ByteArrayOutputStream();
        byte[] buffer = new byte[4096];
        int count;
        while ((count = input.read(buffer)) != -1) {
            if (output.size() + count > limit) throw new IllegalStateException("同步文件超出大小限制");
            output.write(buffer, 0, count);
        }
        return output.toByteArray();
    }

    private static IllegalStateException graphError(int status) {
        switch (status) {
            case 401: return new IllegalStateException("请重新登录 Microsoft 并授权 OneDrive");
            case 403: return new IllegalStateException("OneDrive 未授权读写，请检查授权和登录账号");
            case 404: return new IllegalStateException("OneDrive 找不到同步目录，请检查登录账号");
            case 429: case 503: return new IllegalStateException("OneDrive 暂时繁忙，会稍后重试");
            default: return new IllegalStateException("OneDrive 暂未完成同步，稍后重试");
        }
    }

    private static byte[] bytes(String text) { return text.getBytes(StandardCharsets.UTF_8); }

    private static String urlBase64(byte[] bytes) {
        return Base64.encodeToString(bytes, Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING);
    }

    private static String random() {
        byte[] bytes = new byte[32];
        new SecureRandom().nextBytes(bytes);
        return urlBase64(bytes);
    }

    private static final class Reply {
        final int status;
        final byte[] body;
        final String redirect;
        final int retrySeconds;

        Reply(int status, byte[] body, String redirect, int retrySeconds) {
            this.status = status;
            this.body = body;
            this.redirect = redirect;
            this.retrySeconds = retrySeconds;
        }
    }
}
