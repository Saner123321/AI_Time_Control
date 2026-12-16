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
        MobileSync mobile = new MobileSync(this);
        if (mobile.paired() && mobile.signedIn()) {
            showMobile(mobile, requestId);
            return;
        }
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

    private void showMobile(MobileSync mobile, String requestId) {
        if (!mobile.ready()) {
            new AlertDialog.Builder(this).setTitle("奖励时间")
                .setMessage(mobile.pending() ? "主电脑正在确认兑换。额度到账后，回到这里使用。"
                    : "请先在奖励时间兑换 10 分钟额度。")
                .setNegativeButton("返回", (view, button) -> finish())
                .setPositiveButton("打开奖励时间", (view, button) -> {
                    startActivity(new Intent(this, MainActivity.class));
                    finish();
                }).setOnCancelListener(view -> finish()).show();
            return;
        }
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("使用 10 分钟奖励额度")
            .setMessage("额度已由主电脑确认。确认后按当前 Curbox 规则开放。")
            .setNegativeButton("取消", (view, button) -> finish())
            .setPositiveButton("使用额度", null).setOnCancelListener(view -> finish()).create();
        dialog.setCanceledOnTouchOutside(false);
        dialog.show();
        Button use = dialog.getButton(AlertDialog.BUTTON_POSITIVE);
        use.setFilterTouchesWhenObscured(true);
        use.setOnClickListener(view -> {
            if (SystemClock.elapsedRealtime() - openedAt > 60_000) {
                dialog.setMessage("请求已超时。请返回 Curbox 重新打开。");
                use.setEnabled(false);
                return;
            }
            try {
                mobile.consume();
                setResult(RESULT_OK, new Intent().putExtra("request_id", requestId));
                finish();
            } catch (IllegalStateException error) {
                dialog.setMessage(error.getMessage());
                use.setEnabled(false);
            }
        });
    }

    @Override public void onBackPressed() {
        if (!spending) super.onBackPressed();
    }
}
