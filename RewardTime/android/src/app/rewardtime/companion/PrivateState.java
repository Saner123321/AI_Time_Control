package app.rewardtime.companion;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.Arrays;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class PrivateState {
    private static final String ALIAS = "RewardTime.OneDrive.v1";
    final SharedPreferences prefs;

    PrivateState(Context context) {
        prefs = context.getSharedPreferences("onedrive", Context.MODE_PRIVATE);
    }

    String secret(String name) throws Exception {
        String encoded = prefs.getString(name, "");
        if (encoded.isEmpty()) return "";
        byte[] data = Base64.decode(encoded, Base64.NO_WRAP);
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(128, Arrays.copyOf(data, 12)));
        cipher.updateAAD(name.getBytes(StandardCharsets.UTF_8));
        return new String(cipher.doFinal(data, 12, data.length - 12), StandardCharsets.UTF_8);
    }

    void saveSecret(String name, String value) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, key());
        cipher.updateAAD(name.getBytes(StandardCharsets.UTF_8));
        byte[] data = cipher.doFinal(value.getBytes(StandardCharsets.UTF_8));
        byte[] encoded = Arrays.copyOf(cipher.getIV(), 12 + data.length);
        System.arraycopy(data, 0, encoded, 12, data.length);
        save(prefs.edit().putString(name, Base64.encodeToString(encoded, Base64.NO_WRAP)));
    }

    static void save(SharedPreferences.Editor editor) {
        if (!editor.commit()) throw new IllegalStateException("无法保存奖励状态，请检查手机存储空间");
    }

    private static synchronized SecretKey key() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(ALIAS)) return (SecretKey) store.getKey(ALIAS, null);
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256).build());
        return generator.generateKey();
    }
}
