package app.rewardtime.companion;

import android.content.Context;
import android.content.SharedPreferences;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;
import org.json.JSONObject;

final class RewardHost {
    private final URL endpoint;
    private final String token;
    private final String pin;

    RewardHost(String base, String token, String pin) throws Exception {
        endpoint = new URL(base.trim());
        if (!endpoint.getProtocol().equals("https") || endpoint.getHost().isEmpty() || endpoint.getUserInfo() != null
            || !(endpoint.getPath().isEmpty() || endpoint.getPath().equals("/")) || endpoint.getRef() != null
            || endpoint.getQuery() != null || !token.matches("[a-f0-9]{64}") || !pin.matches("[a-f0-9]{64}")) {
            throw new IllegalArgumentException("请填写主机给出的 HTTPS 地址、令牌和证书指纹");
        }
        this.token = token;
        this.pin = pin;
    }

    static RewardHost saved(Context context) throws Exception {
        SharedPreferences saved = Curbox.prefs(context);
        return new RewardHost(saved.getString("endpoint", ""), saved.getString("token", ""), saved.getString("pin", ""));
    }

    JSONObject account() throws Exception { return request("/v1/account", null); }

    void redeem(String requestId) throws Exception {
        JSONObject payload = new JSONObject().put("condition", Curbox.CONDITION).put("request", requestId);
        JSONObject result = request("/v1/curbox/redeem", payload);
        if (!"curbox".equals(result.optString("target")) || result.optInt("minutes") != 10
            || !result.optString("id").matches("[a-f0-9]{32}")) {
            throw new IllegalStateException("主机未确认兑换");
        }
    }

    private JSONObject request(String path, JSONObject payload) throws Exception {
        X509TrustManager trust = new X509TrustManager() {
            @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            @Override public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                throw new CertificateException("Client certificates are not accepted");
            }
            @Override public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                if (chain == null || chain.length == 0) throw new CertificateException("Missing server certificate");
                chain[0].checkValidity();
                try {
                    String actual = Curbox.hex(MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded()));
                    if (!pin.equals(actual)) throw new CertificateException("Unexpected pairing certificate");
                } catch (java.security.NoSuchAlgorithmException error) {
                    throw new CertificateException(error);
                }
            }
        };
        SSLContext tls = SSLContext.getInstance("TLS");
        tls.init(null, new TrustManager[]{trust}, null);
        HttpsURLConnection connection = (HttpsURLConnection) new URL(endpoint, path).openConnection();
        connection.setSSLSocketFactory(tls.getSocketFactory());
        // The paired certificate itself is the server identity, including when its private IP changes.
        connection.setHostnameVerifier((host, session) -> endpoint.getHost().equalsIgnoreCase(host));
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(3500);
        connection.setReadTimeout(4500);
        connection.setRequestProperty("Authorization", "Bearer " + token);
        try {
            if (payload != null) {
                byte[] data = payload.toString().getBytes(StandardCharsets.UTF_8);
                connection.setRequestMethod("POST");
                connection.setRequestProperty("Content-Type", "application/json");
                connection.setDoOutput(true);
                connection.setFixedLengthStreamingMode(data.length);
                try (OutputStream output = connection.getOutputStream()) { output.write(data); }
            }
            int status = connection.getResponseCode();
            InputStream body = status == 200 ? connection.getInputStream() : connection.getErrorStream();
            if (body == null) throw new IllegalStateException("主机未返回确认");
            try (InputStream input = body; ByteArrayOutputStream output = new ByteArrayOutputStream()) {
                byte[] buffer = new byte[1024];
                int count;
                while ((count = input.read(buffer)) != -1) {
                    if (output.size() + count > 16384) throw new IllegalStateException("主机响应超出范围");
                    output.write(buffer, 0, count);
                }
                JSONObject result = new JSONObject(output.toString("UTF-8"));
                if (status != 200) throw new IllegalStateException(result.optString("error", "主机拒绝此请求"));
                return result;
            }
        } finally {
            connection.disconnect();
        }
    }
}
