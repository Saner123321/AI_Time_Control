package app.rewardtime.companion;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.content.SharedPreferences;
import android.content.pm.ResolveInfo;
import android.os.Bundle;
import android.os.IBinder;
import android.text.InputType;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.util.LinkedHashMap;
import java.util.Map;
import org.json.JSONObject;
import neth.iecal.curbox.api.ICurboxApi;

public final class MainActivity extends Activity {
    private static final int REQUEST_PERMISSION = 42;
    private TextView balance;
    private TextView status;
    private EditText endpoint;
    private EditText token;
    private EditText pin;
    private String pendingPackage;
    private ServiceConnection connection;

    @Override protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        if (saved != null) pendingPackage = saved.getString("pending_package");
        SharedPreferences prefs = Curbox.prefs(this);
        LinearLayout page = new LinearLayout(this);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setPadding(dp(24), dp(24), dp(24), dp(24));
        ScrollView scroll = new ScrollView(this);
        scroll.addView(page);
        setContentView(scroll);
        balance = paragraph(page, "奖励余额", 28);
        status = paragraph(page, "输入 Windows 奖励主机的配对信息。", 16);
        endpoint = field(page, "主机 HTTPS 地址", prefs.getString("endpoint", ""), InputType.TYPE_TEXT_VARIATION_URI);
        token = field(page, "Android 配对令牌", prefs.getString("token", ""), InputType.TYPE_TEXT_VARIATION_PASSWORD);
        pin = field(page, "证书 SHA-256 指纹", prefs.getString("pin", ""), InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD);
        addButton(page, "验证并保存连接", this::connectHost);
        addButton(page, "刷新余额", this::refresh);
        addButton(page, "注册 Curbox 兑换条件", this::chooseCurbox);
        paragraph(page, "注册后，在 Curbox 的测试规则中选择「兑换 10 分钟奖励时间」，并将开放时长设为 10 分钟。", 15);
        if (prefs.contains("endpoint")) refresh();
    }

    private int dp(int value) { return Math.round(getResources().getDisplayMetrics().density * value); }

    private TextView paragraph(LinearLayout parent, String value, int size) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(size);
        view.setPadding(0, dp(8), 0, dp(8));
        parent.addView(view);
        return view;
    }

    private EditText field(LinearLayout parent, String label, String value, int type) {
        TextView caption = paragraph(parent, label, 15);
        EditText input = new EditText(this);
        input.setId(android.view.View.generateViewId());
        caption.setLabelFor(input.getId());
        input.setSingleLine();
        input.setInputType(InputType.TYPE_CLASS_TEXT | type);
        input.setText(value);
        parent.addView(input);
        return input;
    }

    private void addButton(LinearLayout parent, String label, Runnable action) {
        Button button = new Button(this);
        button.setAllCaps(false);
        button.setText(label);
        button.setOnClickListener(view -> action.run());
        parent.addView(button, ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
    }

    private void showAccount(JSONObject account) {
        balance.setText("可兑换 " + account.optInt("balance") + " 分钟");
        status.setText("今日已赚 " + account.optInt("earned_today") + " / " + account.optInt("cap") + " 分钟");
    }

    private void connectHost() {
        String address = endpoint.getText().toString().trim();
        String secret = token.getText().toString().trim();
        String fingerprint = pin.getText().toString().trim().toLowerCase(java.util.Locale.ROOT);
        status.setText("正在验证主机…");
        worker(() -> {
            JSONObject account = new RewardHost(address, secret, fingerprint).account();
            boolean stored = Curbox.prefs(this).edit().putString("endpoint", address).putString("token", secret)
                .putString("pin", fingerprint).commit();
            if (!stored) throw new IllegalStateException("无法保存主机连接");
            runOnUiThread(() -> showAccount(account));
        });
    }

    private void refresh() {
        worker(() -> {
            JSONObject account = RewardHost.saved(this).account();
            runOnUiThread(() -> showAccount(account));
        });
    }

    private void chooseCurbox() {
        Map<String, String> choices = new LinkedHashMap<>();
        for (ResolveInfo result : getPackageManager().queryIntentServices(new Intent(Curbox.ACTION_PREFIX + "BIND"), 0)) {
            String pkg = result.serviceInfo.packageName;
            choices.put(pkg, result.loadLabel(getPackageManager()) + " (" + pkg + ")");
        }
        if (choices.isEmpty()) {
            status.setText("找不到支持 Binder API 的 Curbox 安装");
            return;
        }
        String[] packages = choices.keySet().toArray(new String[0]);
        String[] labels = choices.values().toArray(new String[0]);
        new AlertDialog.Builder(this).setTitle("选择 Curbox 安装").setItems(labels, (dialog, index) -> bind(packages[index], true)).show();
    }

    private void bind(String pkg, boolean canAskPermission) {
        disconnect();
        pendingPackage = pkg;
        status.setText("正在连接 Curbox…");
        connection = new ServiceConnection() {
            @Override public void onServiceConnected(ComponentName name, IBinder service) {
                ICurboxApi api = ICurboxApi.Stub.asInterface(service);
                worker(() -> {
                    int version = api.apiVersion();
                    if (version < 3) throw new IllegalStateException("Curbox API 版本至少需要 3");
                    if (!api.isGranted()) {
                        runOnUiThread(() -> {
                            if (connection != this || isDestroyed()) return;
                            disconnect();
                            if (canAskPermission) requestPermission(pkg);
                            else status.setText("Curbox 尚未授权。请检查其 API 设置。");
                        });
                        return;
                    }
                    String result = Curbox.register(MainActivity.this, pkg, api);
                    runOnUiThread(() -> {
                        if (connection != this || isDestroyed()) return;
                        status.setText("OK".equals(result) ? "Curbox API " + version + " · 兑换条件已注册" : "注册失败 · " + result);
                        disconnect();
                    });
                });
            }
            @Override public void onServiceDisconnected(ComponentName name) { status.setText("Curbox 连接已中断"); }
            @Override public void onNullBinding(ComponentName name) { status.setText("Curbox API 不可用"); disconnect(); }
        };
        if (!bindService(Curbox.intent("BIND", pkg), connection, Context.BIND_AUTO_CREATE)) {
            connection = null;
            status.setText("无法绑定 Curbox API");
        }
    }

    private void requestPermission(String pkg) {
        new AlertDialog.Builder(this).setTitle("Curbox API 授权")
            .setMessage("Curbox 的授权覆盖完整公开 API。奖励时间使用它注册兑换条件。请在 Curbox 审核应用名称和包名。")
            .setNegativeButton("取消", null).setPositiveButton("去授权", (dialog, choice) -> {
                try { startActivityForResult(Curbox.intent("REQUEST_PERMISSION", pkg), REQUEST_PERMISSION); }
                catch (RuntimeException error) { status.setText("找不到 Curbox 授权页面"); }
            }).show();
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == REQUEST_PERMISSION && pendingPackage != null) bind(pendingPackage, false);
    }

    @Override protected void onSaveInstanceState(Bundle out) {
        out.putString("pending_package", pendingPackage);
        super.onSaveInstanceState(out);
    }

    private void disconnect() {
        if (connection != null) {
            unbindService(connection);
            connection = null;
        }
    }

    @Override protected void onDestroy() {
        disconnect();
        super.onDestroy();
    }

    private interface Work { void run() throws Exception; }

    private void worker(Work work) {
        new Thread(() -> {
            try { work.run(); }
            catch (Exception error) {
                String message = error instanceof IllegalArgumentException || error instanceof IllegalStateException
                    ? error.getMessage() : error.getClass().getSimpleName();
                runOnUiThread(() -> { if (!isDestroyed()) status.setText("操作未完成 · " + message); });
            }
        }, "reward-time-client").start();
    }
}
