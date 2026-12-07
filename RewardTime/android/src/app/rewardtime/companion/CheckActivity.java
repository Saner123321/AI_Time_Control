package app.rewardtime.companion;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.WindowManager;
import android.widget.Button;

public final class CheckActivity extends Activity {
    private boolean spending;
    private long openedAt;

    @Override protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        setResult(RESULT_CANCELED);
        Intent intent = getIntent();
        if (saved != null || !Curbox.validCaller(this, intent, getCallingPackage())) {
            finish();
            return;
        }
        openedAt = SystemClock.elapsedRealtime();
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        String requestId = intent.getStringExtra("request_id");
        AlertDialog dialog = new AlertDialog.Builder(this)
            .setTitle("兑换 10 分钟")
            .setMessage("确认后从奖励账户扣除 10 分钟。实际开放时长由此 Curbox 规则设置。")
            .setNegativeButton("取消", (view, button) -> finish())
            .setPositiveButton("确认兑换", null)
            .setOnCancelListener(view -> finish())
            .create();
        dialog.setCanceledOnTouchOutside(false);
        dialog.show();
        Button confirm = dialog.getButton(AlertDialog.BUTTON_POSITIVE);
        confirm.setFilterTouchesWhenObscured(true);
        confirm.setOnClickListener(view -> {
            if (spending) return;
            if (SystemClock.elapsedRealtime() - openedAt > 60_000) {
                dialog.setMessage("请求已超时。请返回 Curbox 重新打开。") ;
                confirm.setEnabled(false);
                return;
            }
            spending = true;
            confirm.setEnabled(false);
            dialog.setCancelable(false);
            dialog.getButton(AlertDialog.BUTTON_NEGATIVE).setEnabled(false);
            dialog.setMessage("正在核对奖励账户…");
            new Thread(() -> {
                try {
                    RewardHost.saved(this).redeem(requestId);
                    runOnUiThread(() -> {
                        if (isFinishing() || isDestroyed()) return;
                        setResult(RESULT_OK, new Intent().putExtra("request_id", requestId));
                        finish();
                    });
                } catch (Exception error) {
                    String reason = error instanceof IllegalStateException ? error.getMessage() : "无法确认主机响应。请查看余额和流水。";
                    runOnUiThread(() -> {
                        if (isFinishing() || isDestroyed()) return;
                        spending = false;
                        dialog.setMessage(reason);
                        dialog.setCancelable(true);
                        confirm.setEnabled(true);
                        dialog.getButton(AlertDialog.BUTTON_NEGATIVE).setEnabled(true);
                    });
                }
            }, "reward-time-redemption").start();
        });
    }

    @Override public void onBackPressed() {
        if (!spending) super.onBackPressed();
    }
}
