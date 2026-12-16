package app.rewardtime.companion;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.content.SharedPreferences;
import android.content.pm.ResolveInfo;
import android.content.res.ColorStateList;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.IBinder;
import android.provider.DocumentsContract;
import android.text.InputType;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import org.json.JSONArray;
import org.json.JSONObject;
import neth.iecal.curbox.api.ICurboxApi;

public final class MainActivity extends Activity {
    private static final int REQUEST_PERMISSION = 42;
    private static final int REQUEST_PAIR_FILE = 43;
    private static final int CANVAS = 0xfff0f3fa;
    private static final int INK = 0xff17243c;
    private static final int MUTED = 0xff495773;
    private static final int ACCENT = 0xff454faf;
    private static final int GOOD = 0xff146550;
    private static final int OUTLINE = 0xffcdd5e4;
    private static final long DAY = 86_400_000;
    private static final ExecutorService WORK = Executors.newSingleThreadExecutor();
    private final Handler timer = new Handler(Looper.getMainLooper());
    private final Runnable tick = this::tick;
    private MobileSync mobile;
    private TextView balance;
    private TextView earned;
    private TextView focus;
    private TextView status;
    private TextView exchange;
    private TextView daily;
    private LinearLayout audit;
    private Button redeem;
    private Button signIn;
    private boolean refreshing;
    private EditText endpoint;
    private EditText token;
    private EditText pin;
    private String pendingPackage;
    private ServiceConnection connection;

    @Override protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        if (saved != null) pendingPackage = saved.getString("pending_package");
        mobile = new MobileSync(this);
        getWindow().setStatusBarColor(CANVAS);
        getWindow().setNavigationBarColor(CANVAS);
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        LinearLayout page = new LinearLayout(this);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setPadding(dp(16), dp(16), dp(16), dp(24));
        page.setBackgroundColor(CANVAS);
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.addView(page);
        setContentView(scroll);
        LinearLayout header = row(page);
        TextView title = paragraph(header, "奖励时间", 27);
        title.setTypeface(null, Typeface.BOLD);
        title.setLayoutParams(new LinearLayout.LayoutParams(0, -2, 1));
        button(header, "刷新", this::refresh, false).setLayoutParams(new LinearLayout.LayoutParams(-2, -2));

        LinearLayout overview = card(page, null);
        LinearLayout metrics = row(overview);
        balance = metric(metrics, "可用余额", ACCENT);
        earned = metric(metrics, "今日获得", GOOD);
        focus = metric(metrics, "有效专注", INK);
        divider(overview);
        status = paragraph(overview, "等待同步", 14);
        status.setTextColor(MUTED);
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);

        LinearLayout quota = card(page, "额度兑换");
        exchange = paragraph(quota, "", 15);
        exchange.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        redeem = button(quota, "兑换 10 分钟", this::confirmOrder, true);

        daily = paragraph(card(page, "今日奖励规则"), "—", 15);
        audit = card(page, "奖励流水");
        paragraph(audit, "暂无流水", 15);

        LinearLayout settings = card(page, "跨设备同步");
        button(settings, "导入主电脑的配对文件", this::choosePairing, false);
        signIn = button(settings, "登录 OneDrive", this::signIn, false);
        button(settings, "注册 Curbox 兑换条件", this::chooseCurbox, false);
        button(settings, "直连主机设置", this::hostSettings, false);
        renderCached(null);
        if (saved == null) authorizationCallback(getIntent());
    }

    private int dp(int value) { return Math.round(getResources().getDisplayMetrics().density * value); }

    private LinearLayout row(LinearLayout parent) {
        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER_VERTICAL);
        parent.addView(row, -1, -2);
        return row;
    }

    private LinearLayout card(LinearLayout parent, String title) {
        LinearLayout card = new LinearLayout(this);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setPadding(dp(14), dp(10), dp(14), dp(10));
        GradientDrawable surface = new GradientDrawable();
        surface.setColor(0xffffffff);
        surface.setCornerRadius(dp(12));
        surface.setStroke(dp(1), OUTLINE);
        card.setBackground(surface);
        LinearLayout.LayoutParams layout = new LinearLayout.LayoutParams(-1, -2);
        layout.bottomMargin = dp(12);
        parent.addView(card, layout);
        if (title != null) paragraph(card, title, 17).setTypeface(null, Typeface.BOLD);
        return card;
    }

    private TextView metric(LinearLayout parent, String label, int color) {
        LinearLayout column = new LinearLayout(this);
        column.setOrientation(LinearLayout.VERTICAL);
        parent.addView(column, new LinearLayout.LayoutParams(0, -2, 1));
        paragraph(column, label, 14).setTextColor(MUTED);
        TextView value = paragraph(column, "—", 20);
        value.setTextColor(color);
        value.setTypeface(null, Typeface.BOLD);
        return value;
    }

    private void divider(LinearLayout parent) {
        View line = new View(this);
        line.setBackgroundColor(OUTLINE);
        parent.addView(line, -1, dp(1));
    }

    private TextView paragraph(LinearLayout parent, String value, int size) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(size);
        view.setTextColor(INK);
        view.setPadding(0, dp(5), 0, dp(5));
        parent.addView(view);
        return view;
    }

    private EditText field(LinearLayout parent, String label, String value, int type) {
        TextView caption = paragraph(parent, label, 15);
        EditText input = new EditText(this);
        input.setId(View.generateViewId());
        caption.setLabelFor(input.getId());
        input.setSingleLine();
        input.setInputType(InputType.TYPE_CLASS_TEXT | type);
        input.setText(value);
        parent.addView(input);
        return input;
    }

    private Button button(LinearLayout parent, String label, Runnable action, boolean primary) {
        Button button = new Button(this);
        button.setAllCaps(false);
        button.setText(label);
        button.setMinHeight(dp(48));
        int[][] states = {{-android.R.attr.state_enabled}, {}};
        button.setBackgroundTintList(new ColorStateList(states, new int[]{OUTLINE, primary ? ACCENT : CANVAS}));
        button.setTextColor(new ColorStateList(states, new int[]{MUTED, primary ? 0xffffffff : ACCENT}));
        button.setOnClickListener(view -> action.run());
        parent.addView(button, ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        return button;
    }

    private void showAccount(JSONObject account, int available, boolean today) {
        balance.setText(available + " 分钟");
        earned.setText(today && !account.isNull("earned_today") ? account.optInt("earned_today") + " 分钟" : "—");
        int seconds = account.optInt("focus_seconds");
        focus.setText(today && !account.isNull("focus_seconds") ? seconds / 60 + " 分 " + seconds % 60 + " 秒" : "—");
        JSONObject rule = account.optJSONObject("daily_rule");
        daily.setText(today && rule != null ? "首次专注 10 分钟奖励 5 分钟\n每满 " + rule.optInt("focus_minutes")
            + " 分钟再奖 10 分钟\n常规奖励上限 " + account.optInt("cap") + " 分钟" : "等待同步今日规则");
        if (audit.getChildCount() > 1) audit.removeViews(1, audit.getChildCount() - 1);
        JSONArray records = account.optJSONArray("audit");
        if (records == null || records.length() == 0) paragraph(audit, "暂无流水", 15);
        SimpleDateFormat time = new SimpleDateFormat("MM-dd HH:mm", Locale.CHINA);
        time.setTimeZone(TimeZone.getTimeZone("Asia/Shanghai"));
        for (int i = 0; records != null && i < records.length(); i++) {
            JSONObject item = records.optJSONObject(i);
            if (item == null) continue;
            if (i != 0) divider(audit);
            String kind = item.optString("kind");
            String label = "earned".equals(kind) ? "获得" : "redeemed".equals(kind) ? "兑换"
                : "expired".equals(kind) ? "过期" : "task_planned".equals(kind) ? "预设任务" : "达到上限";
            paragraph(audit, time.format(new Date(item.optLong("at"))) + "   " + label + "   " + item.optInt("minutes") + " 分钟", 14);
        }
    }

    private void hostSettings() {
        SharedPreferences prefs = Curbox.prefs(this);
        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(20), 0, dp(20), 0);
        endpoint = field(content, "主机 HTTPS 地址", prefs.getString("endpoint", ""), InputType.TYPE_TEXT_VARIATION_URI);
        token = field(content, "Android 配对令牌", prefs.getString("token", ""), InputType.TYPE_TEXT_VARIATION_PASSWORD);
        pin = field(content, "证书 SHA-256 指纹", prefs.getString("pin", ""), InputType.TYPE_TEXT_VARIATION_PASSWORD);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("直连主机设置").setView(content)
            .setNegativeButton("取消", null).setPositiveButton("验证并保存连接", (view, choice) -> connectHost()).create();
        dialog.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        dialog.show();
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
            runOnUiThread(() -> showDirectAccount(account));
        });
    }

    private void refresh() {
        if (mobile.paired() && mobile.signedIn()) syncMobile(false);
        else if (Curbox.prefs(this).contains("endpoint")) worker(() -> {
                JSONObject account = RewardHost.saved(this).account();
                runOnUiThread(() -> showDirectAccount(account));
            });
        else renderCached(null);
    }

    private void showDirectAccount(JSONObject account) {
        if (isDestroyed() || mobile.signedIn()) return;
        renderCached(null);
        showAccount(account, account.optInt("balance"), true);
        status.setText(mobile.paired() ? "已与电脑直连 · 等待 OneDrive 登录" : "已与电脑直连");
    }

    private void renderCached(String issue) {
        if (isDestroyed()) return;
        String message = "导入主电脑的配对文件后可连接 OneDrive";
        long now = System.currentTimeMillis();
        boolean insufficient = false;
        if (mobile.paired() && !mobile.signedIn()) message = "已配对 · 请登录 OneDrive";
        if (mobile.signedIn()) message = "OneDrive · 等待主电脑同步";
        try {
            JSONObject frame = mobile.cached();
            if (frame != null) {
                JSONObject account = frame.getJSONObject("account");
                JSONArray expiries = account.getJSONArray("expiries");
                int available = 0;
                for (int i = 0; i < expiries.length(); i++) {
                    JSONArray credit = expiries.getJSONArray(i);
                    if (credit.getLong(0) > now) available += credit.getInt(1);
                }
                long beijingDay = Math.floorDiv(now + 28_800_000, DAY) * DAY - 28_800_000;
                showAccount(account, available, account.getLong("day") == beijingDay);
                SimpleDateFormat format = new SimpleDateFormat("MM-dd HH:mm", Locale.CHINA);
                message = "OneDrive · 主电脑 " + format.format(new Date(frame.getLong("at")));
                if (now - frame.getLong("at") > 4 * 60_000) message += " · 上次同步";
                else insufficient = available < 10;
            }
        } catch (Exception error) { message = "无法读取上次同步的余额"; }
        status.setText(issue != null ? message + "\n" + issue : message);
        signIn.setEnabled(mobile.paired());
        signIn.setText(mobile.signedIn() ? "重新登录 OneDrive" : "登录 OneDrive");
        redeem.setEnabled(mobile.paired() && mobile.signedIn() && !mobile.pending() && !mobile.ready()
            && now >= mobile.lastUse() + 600_000 && !refreshing && !insufficient);
        String receipt = mobile.receiptMessage();
        exchange.setText(mobile.pending() ? "已保存申请，等待主电脑确认扣款和回传。"
            : !receipt.isEmpty() ? receipt : insufficient ? "可用余额满 10 分钟后可兑换。"
            : mobile.paired() ? "主电脑确认后，可在 Curbox 使用。" : "直连时请从 Curbox 的拦截页兑换。");
    }

    private void confirmOrder() {
        new AlertDialog.Builder(this).setTitle("兑换 10 分钟")
            .setMessage("主电脑将从共享余额扣除 10 分钟。额度到账后，从 Curbox 拦截页使用。")
            .setNegativeButton("取消", null).setPositiveButton("提交申请", (dialog, choice) -> syncMobile(true)).show();
    }

    private void syncMobile(boolean submit) {
        if (refreshing || isDestroyed()) return;
        refreshing = true;
        renderCached("正在同步…");
        WORK.execute(() -> {
            String issue = null;
            try {
                if (submit) mobile.order();
                mobile.refresh();
            } catch (Exception error) { issue = readable(error); }
            String result = issue;
            runOnUiThread(() -> {
                refreshing = false;
                renderCached(result);
            });
        });
    }

    private void choosePairing() {
        Intent intent = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*");
        intent.putExtra(DocumentsContract.EXTRA_INITIAL_URI,
            DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:Download"));
        startActivityForResult(intent, REQUEST_PAIR_FILE);
    }

    private void signIn() {
        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(20), 0, dp(20), 0);
        paragraph(content, "登录与主电脑相同的 OneDrive 账号。", 15);
        EditText client = field(content, "Microsoft 应用程序（客户端）ID",
            getPreferences(MODE_PRIVATE).getString("client_id", ""), InputType.TYPE_TEXT_VARIATION_NORMAL);
        new AlertDialog.Builder(this).setTitle("登录 OneDrive").setView(content).setNegativeButton("取消", null)
            .setPositiveButton("继续", (dialog, choice) -> {
                String id = client.getText().toString().trim();
                worker(() -> {
                    Uri url = mobile.drive.authorize(id);
                    PrivateState.save(getPreferences(MODE_PRIVATE).edit().putString("client_id", id));
                    runOnUiThread(() -> {
                        try { startActivity(new Intent(Intent.ACTION_VIEW, url)); }
                        catch (RuntimeException error) { renderCached("请先安装可打开 Microsoft 登录页的浏览器"); }
                    });
                });
            }).show();
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        authorizationCallback(intent);
    }

    private void authorizationCallback(Intent intent) {
        if (!Intent.ACTION_VIEW.equals(intent.getAction()) || intent.getData() == null || !mobile.paired()) return;
        worker(() -> {
            mobile.drive.finishAuthorization(intent.getData());
            runOnUiThread(this::refresh);
        });
    }

    @Override protected void onStart() {
        super.onStart();
        refresh();
        timer.postDelayed(tick, 12_000);
    }

    @Override protected void onStop() {
        timer.removeCallbacks(tick);
        super.onStop();
    }

    private void tick() {
        if (mobile.paired() && mobile.signedIn()) refresh();
        timer.postDelayed(tick, mobile.pending() ? 12_000 : 30_000);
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
        if (requestCode == REQUEST_PAIR_FILE && resultCode == RESULT_OK && data != null && data.getData() != null) {
            worker(() -> {
                try (InputStream input = getContentResolver().openInputStream(data.getData())) {
                    if (input == null) throw new IllegalStateException("无法打开配对文件");
                    mobile.pair(new String(OneDrive.readLimited(input, 4096), StandardCharsets.UTF_8));
                }
                runOnUiThread(this::refresh);
            });
        }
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
        WORK.execute(() -> {
            try { work.run(); }
            catch (Exception error) {
                runOnUiThread(() -> renderCached(readable(error)));
            }
        });
    }

    private static String readable(Exception error) {
        if (error instanceof IllegalArgumentException || error instanceof IllegalStateException) return error.getMessage();
        if (error instanceof javax.crypto.AEADBadTagException) return "无法验证配对密钥，请检查 OneDrive 账号和主设备";
        if (error instanceof java.io.IOException) return "暂时连不上同步服务，稍后重试";
        return "操作未确认，请检查连接状态后重试";
    }
}
