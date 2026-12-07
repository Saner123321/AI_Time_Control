package app.rewardtime.companion;

import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.os.Build;
import android.os.Bundle;
import java.security.MessageDigest;
import java.util.Arrays;
import neth.iecal.curbox.api.ICurboxApi;

final class Curbox {
    static final String ACTION_PREFIX = "neth.iecal.curbox.api.";
    static final String CONDITION = "reward10.v1";
    static final String LABEL = "兑换 10 分钟奖励时间";
    static final String PREFS = "reward_time";

    static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    static Intent intent(String action, String pkg) {
        return new Intent(ACTION_PREFIX + action).setPackage(pkg);
    }

    static boolean validCaller(Context context, Intent request, String caller) {
        SharedPreferences saved = prefs(context);
        if (caller == null || !caller.equals(saved.getString("curbox_package", null))) return false;
        if (!(ACTION_PREFIX + "CHECK_UNLOCK_CONDITION").equals(request.getAction())) return false;
        try {
            String id = request.getStringExtra("request_id");
            return CONDITION.equals(request.getStringExtra("condition_id")) && id != null && !id.isEmpty()
                && id.length() <= 100 && saved.getString("curbox_signers", "").equals(signers(context, caller));
        } catch (Exception error) {
            return false;
        }
    }

    @SuppressWarnings("deprecation")
    static String signers(Context context, String pkg) throws Exception {
        PackageManager manager = context.getPackageManager();
        PackageInfo info = manager.getPackageInfo(pkg, Build.VERSION.SDK_INT >= 28
            ? PackageManager.GET_SIGNING_CERTIFICATES : PackageManager.GET_SIGNATURES);
        Signature[] signatures = Build.VERSION.SDK_INT >= 28 ? info.signingInfo.getApkContentsSigners() : info.signatures;
        if (signatures == null || signatures.length == 0) throw new SecurityException("无签名信息");
        String[] hashes = new String[signatures.length];
        for (int i = 0; i < signatures.length; i++) hashes[i] = hex(MessageDigest.getInstance("SHA-256").digest(signatures[i].toByteArray()));
        Arrays.sort(hashes);
        return String.join(",", hashes);
    }

    static String hex(byte[] bytes) {
        StringBuilder out = new StringBuilder();
        for (byte value : bytes) out.append(Character.forDigit((value >> 4) & 15, 16)).append(Character.forDigit(value & 15, 16));
        return out.toString();
    }

    static String register(Context context, String pkg, ICurboxApi api) throws Exception {
        String signer = signers(context, pkg);
        Bundle args = new Bundle();
        args.putString("id", CONDITION);
        args.putString("label", LABEL);
        args.putString("activity", CheckActivity.class.getName());
        String result = api.execute("REGISTER_UNLOCK_CONDITION", args);
        if ("OK".equals(result)) {
            boolean saved = prefs(context).edit().putString("curbox_package", pkg).putString("curbox_signers", signer).commit();
            if (!saved) throw new IllegalStateException("无法保存 Curbox 配对");
        }
        return result;
    }
}
