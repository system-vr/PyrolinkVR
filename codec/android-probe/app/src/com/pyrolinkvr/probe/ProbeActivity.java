package com.pyrolinkvr.probe;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.ContentValues;
import android.graphics.Color;
import android.net.Uri;
import android.net.wifi.WifiInfo;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Bundle;
import android.provider.MediaStore;
import android.text.method.ScrollingMovementMethod;
import android.util.TypedValue;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;

/**
 * PyrolinkVR on-device probe.
 *
 * <p>Three buttons, one screen of text. It exists to answer two questions that cannot
 * be answered anywhere but the headset: how long the codec takes to decode on the
 * Snapdragon, and what the real Wi-Fi does. Everything it reports is deliberately
 * printed rather than logged, because the result is read on the headset and then
 * screenshotted.
 *
 * <p>Everything the app does is also written to probe.log in the app's external files
 * directory, and an "Export log" button copies it to Downloads and the clipboard, so a
 * crash before anything reaches the screen still leaves evidence.
 */
public class ProbeActivity extends Activity {

    public native static String nativeInfo();
    public native static String nativeDecode(int width, int height, int frames, int mbps, int skip, int clearFirst, int decodeMode);
    public native static String nativeQuadDecode(int frames, int totalMbps, int borrowedCmd, int focusW, int focusH, int prec, int periphW, int periphH);
    // Banded encode/decode correctness check (grey-bar regression). packedMode: 0 = plain
    // CDF 5/3, 1 = wavelet-profile unpacked, 2 = wavelet-profile quad-packed.
    public native static String nativeBandProbe(int width, int height, int mbps, int packedMode);
    public native static String nativeNetwork(int port, int seconds);
    public native static String nativeLadder(int port, int stepSeconds, int maxSteps);
    private native static void nativeSetLogPath(String path);

    private static final String VERSION = "1.8";

    private File logFile;
    private TextView output;
    private boolean nativeReady;
    private String loadError;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        logFile = new File(getExternalFilesDir(null), "probe.log");
        log("=== PyrolinkVR probe " + VERSION + " start ===");
        log("device: " + Build.MODEL + ", Android " + Build.VERSION.RELEASE
                + " (SDK " + Build.VERSION.SDK_INT + "), " + Build.SUPPORTED_ABIS[0]);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(Color.BLACK);
        int pad = dp(12);
        root.setPadding(pad, pad, pad, pad);

        LinearLayout buttons = new LinearLayout(this);
        buttons.setOrientation(LinearLayout.HORIZONTAL);
        buttons.addView(button(R.string.decode_full, () -> runDecode(2064, 2208, "full panel eye")));
        buttons.addView(button(R.string.decode_quest, () -> runDecode(1680, 1760, "Quest 3 eye")));
        buttons.addView(button(R.string.network, this::runNetwork));

        LinearLayout buttons2 = new LinearLayout(this);
        buttons2.setOrientation(LinearLayout.HORIZONTAL);
        buttons2.addView(button(R.string.ladder, this::runLadder));
        buttons2.addView(button(R.string.export_log, this::exportLog));

        // The PFD MR canvas sizes the STREAMER codes today are not either of the panel sizes
        // above, and the on-device decode cost is what decides whether a given canvas fits the
        // frame budget. Measuring the actual extents matters because decode scales with coded
        // pixels: a single 5120-tall canvas is four times the area of a 1280-tall one.
        LinearLayout buttons3 = new LinearLayout(this);
        buttons3.setOrientation(LinearLayout.HORIZONTAL);
        buttons3.addView(button(R.string.decode_canvas_full, () -> runDecode(6216, 2880, "PFD canvas 6216x2880")));
        buttons3.addView(button(R.string.decode_canvas_half, () -> runDecode(3108, 1440, "PFD canvas 3108x1440")));

        root.addView(buttons);
        root.addView(buttons2);
        root.addView(buttons3);

        ScrollView scroll = new ScrollView(this);
        output = new TextView(this);
        output.setTextColor(Color.parseColor("#d0ffd0"));
        output.setTypeface(android.graphics.Typeface.MONOSPACE);
        output.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11);
        output.setMovementMethod(new ScrollingMovementMethod());
        output.setTextIsSelectable(true);
        scroll.addView(output);
        root.addView(scroll, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        setContentView(root);

        // Evidence for load failures: if the installer never extracted the native libs,
        // nativeLibraryDir is empty and the log says exactly that.
        try {
            File libDir = new File(getApplicationInfo().nativeLibraryDir);
            String[] libs = libDir.list();
            log("nativeLibraryDir: " + libDir + " -> "
                    + (libs == null || libs.length == 0 ? "(no libs extracted)" : String.join(", ", libs)));
        } catch (Throwable t) {
            log("nativeLibraryDir check failed: " + t);
        }

        try {
            System.loadLibrary("pyrolinkvr-probe");
            nativeReady = true;
        } catch (Throwable t) {
            loadError = "Library failed to load:\n" + t + "\n\n"
                    + android.util.Log.getStackTraceString(t);
            log("library load FAILED: " + t);
            setText(loadError + "\nTap 'Export log' and send the log back.");
            return;
        }
        log("library loaded");
        try {
            nativeSetLogPath(logFile.getAbsolutePath());
        } catch (Throwable t) {
            log("nativeSetLogPath failed: " + t);
        }

        // Show capability immediately: a device that cannot create a Vulkan device
        // should say so before the user waits through a benchmark to find out.
        new Thread(() -> {
            String info = safe(ProbeActivity::nativeInfo);
            log(info);
            setText(info);

            // ADB-driving hook: `am start --ei decode_w --ei decode_h EXTRA` runs a decode of
            // that extent and prints the result, so a decode measurement can be taken
            // unattended. Tapping buttons is not scriptable, and the decode cost is the number
            // that decides whether a canvas fits the budget.
            var intent = getIntent();
            int w = intent.getIntExtra("decode_w", 0);
            int h = intent.getIntExtra("decode_h", 0);
            // Grey-bar regression: run the banded encode/decode entirely on this device.
            // Triggered separately from a decode measurement because it is a correctness check,
            // not a timing one, and it must not disturb the decode numbers.
            int bandMode = intent.getIntExtra("band_mode", -1);
            if (bandMode >= 0) {
                int bw = intent.getIntExtra("band_w", 2488);
                int bh = intent.getIntExtra("band_h", 2304);
                int bmbps = intent.getIntExtra("band_mbps", 600);
                log("ADB band probe: " + bw + "x" + bh + ", wavelet profile mode " + bandMode
                        + ", " + bmbps + " Mbps");
                String r = safe(() -> nativeBandProbe(bw, bh, bmbps, bandMode));
                log(r);
                log("ADB BAND PROBE DONE");
                try { Thread.sleep(500); } catch (InterruptedException ignored) { }
                finish();
                return;
            }
            if (intent.getIntExtra("decode_quad", 0) > 0) {
                int frames = intent.getIntExtra("decode_frames", 60);
                int mbps = intent.getIntExtra("decode_mbps", 750);
                int borrowed = intent.getIntExtra("borrowed", 2);
                int fw = intent.getIntExtra("focus_w", 1728);
                int fh = intent.getIntExtra("focus_h", 1600);
                int pw = intent.getIntExtra("periph_w", 1036);
                int ph = intent.getIntExtra("periph_h", 960);
                int prec = intent.getIntExtra("prec", 0);
                log("ADB quad decode request: " + frames + " frames, " + mbps + " Mbps, periph="
                        + pw + "x" + ph + ", focus=" + fw + "x" + fh + ", prec=" + prec + ", borrowed=" + borrowed);
                String r = safe(() -> nativeQuadDecode(frames, mbps, borrowed, fw, fh, prec, pw, ph));
                log(r);
                log("ADB QUAD DONE");
                try { Thread.sleep(500); } catch (InterruptedException ignored) { }
                finish();
                return;
            }
            if (w > 0 && h > 0) {
                int frames = intent.getIntExtra("decode_frames", 200);
                int mbps = intent.getIntExtra("decode_mbps", reasonableMbps(w, h));
                int skip = intent.getIntExtra("decode_skip", 0);
                int clear = intent.getIntExtra("decode_clear", 0);
                int decodeMode = intent.getIntExtra("decode_mode", 0);
                log("ADB decode request: " + w + "x" + h + ", " + frames + " frames, " + mbps
                        + " Mbps, skip " + skip + ", clear " + clear + ", mode " + decodeMode);
                runDecode(w, h, frames, mbps, skip, clear, decodeMode, "adb " + w + "x" + h);
                // Signal completion so the harness knows when to read the log.
                log("ADB DECODE DONE");
                try { Thread.sleep(500); } catch (InterruptedException ignored) { }
                finish();
            }
        }).start();
    }

    private interface Action {
        void run();
    }

    private interface Query {
        String run();
    }

    private String safe(Query query) {
        try {
            return query.run();
        } catch (Throwable t) {
            return "FAILED: " + t + "\n" + android.util.Log.getStackTraceString(t);
        }
    }

    private void guarded(Action action) {
        try {
            action.run();
        } catch (Throwable t) {
            setText("FAILED: " + t + "\n" + android.util.Log.getStackTraceString(t));
        }
    }

    private Button button(int label, Action action) {
        Button b = new Button(this);
        b.setText(label);
        b.setAllCaps(false);
        b.setOnClickListener(v -> new Thread(() -> guarded(action)).start());
        return b;
    }

    private void runDecode(int width, int height, String what) {
        runDecode(width, height, 200, reasonableMbps(width, height), 0, 0, 0, what);
    }

    private int reasonableMbps(int width, int height) {
        double mpx = (double) width * height / 1e6;
        // Same operating point as the streamer: ~200 Mbps for a 6216x2880-class canvas, scaled
        // by pixel count, floored so a small canvas is not measured with a starved bitstream.
        int mbps = (int) Math.round(mpx * 11.0);
        return Math.max(50, Math.min(700, mbps));
    }

    private void runDecode(int width, int height, int frames, int mbps, int skip, int clear, int mode, String what) {
        if (!ready("decode")) return;
        show("measuring decode at " + width + "x" + height + " (" + what + ", " + mbps + " Mbps, mode " + mode + ")...");
        String result = safe(() -> nativeDecode(width, height, frames, mbps, skip, clear, mode));
        log(result);
        show(result);
    }

    private void runNetwork() {
        if (!ready("network test")) return;
        String wifi = wifiLinkInfo();
        log(wifi);
        show(wifi + "\nlistening for 15 s - start pyrolinkvr-netprobe --send on the PC now...");
        String result = safe(() -> nativeNetwork(40400, 15))
                + "\n\nIf nothing arrived: check the PC's firewall allows UDP 40400, and that\n"
                + "the sender targets this device's IP on the same network.";
        log(result);
        show(wifi + "\n" + result);
    }

    private void runLadder() {
        if (!ready("Wi-Fi ladder")) return;
        String wifi = wifiLinkInfo();
        log(wifi);
        show(wifi + "\nauto-ladder: start pyrolinkvr-netprobe --ladder --send <this-IP> on the PC.\n"
                + "It measures 3 s windows and finds the clean ceiling itself (~30 s)...");
        String result = safe(() -> nativeLadder(40400, 3, 12));
        log(result);
        show(wifi + "\n" + result);
    }

    // Records the negotiated Wi-Fi link so a throughput number can be read against the
    // link's capacity: 225 Mbps on an 80 MHz link is expected, on 160 MHz it is low.
    // Link speed, band, standard and RSSI come from WifiInfo (ACCESS_WIFI_STATE only).
    // Channel width lives on ScanResult, which needs location permission to populate, so
    // it is added opportunistically and simply omitted when the scan list is empty.
    private String wifiLinkInfo() {
        try {
            WifiManager wm = (WifiManager) getApplicationContext().getSystemService(WIFI_SERVICE);
            WifiInfo info = wm.getConnectionInfo();
            if (info == null) return "Wi-Fi: no connection info";
            StringBuilder sb = new StringBuilder("Wi-Fi: ");
            sb.append(info.getLinkSpeed()).append(" Mbps link");
            int freq = info.getFrequency();
            sb.append(", ").append(freq).append(" MHz");
            sb.append(freq >= 5925 ? " (6 GHz)" : freq >= 4900 ? " (5 GHz)" : " (2.4 GHz)");
            if (Build.VERSION.SDK_INT >= 31) {
                sb.append(", ").append(wifiStandardName(info.getWifiStandard()));
            }
            sb.append(", RSSI ").append(info.getRssi()).append(" dBm");
            String width = scanChannelWidth(wm, freq);
            if (width != null) sb.append(", ").append(width);
            return sb.toString();
        } catch (Throwable t) {
            return "Wi-Fi: info unavailable (" + t + ")";
        }
    }

    private String scanChannelWidth(WifiManager wm, int freq) {
        try {
            if (Build.VERSION.SDK_INT < 30) return null;
            for (android.net.wifi.ScanResult sr : wm.getScanResults()) {
                if (sr.frequency == freq) return channelWidthName(sr.channelWidth);
            }
        } catch (Throwable ignored) {
        }
        return null;
    }

    private static String channelWidthName(int width) {
        switch (width) {
            case android.net.wifi.ScanResult.CHANNEL_WIDTH_20MHZ: return "20 MHz";
            case android.net.wifi.ScanResult.CHANNEL_WIDTH_40MHZ: return "40 MHz";
            case android.net.wifi.ScanResult.CHANNEL_WIDTH_80MHZ: return "80 MHz";
            case android.net.wifi.ScanResult.CHANNEL_WIDTH_160MHZ: return "160 MHz";
            case android.net.wifi.ScanResult.CHANNEL_WIDTH_80MHZ_PLUS_MHZ: return "80+80 MHz";
            case android.net.wifi.ScanResult.CHANNEL_WIDTH_320MHZ: return "320 MHz";
            default: return "width " + width;
        }
    }

    private static String wifiStandardName(int standard) {
        switch (standard) {
            case 4: return "802.11n";
            case 5: return "802.11ac";
            case 6: return "802.11ax (Wi-Fi 6/6E)";
            case 8: return "802.11be (Wi-Fi 7)";
            default: return "standard " + standard;
        }
    }

    private void exportLog() {
        String text = readLog();
        if (text == null) text = "(log file empty or unreadable)";
        try {
            ClipboardManager cm = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
            cm.setPrimaryClip(ClipData.newPlainText("PyrolinkVR probe log", text));
        } catch (Throwable t) {
            log("clipboard failed: " + t);
        }
        try {
            ContentValues values = new ContentValues();
            values.put(MediaStore.MediaColumns.DISPLAY_NAME, "pyrolinkvr-probe.log");
            values.put(MediaStore.MediaColumns.MIME_TYPE, "text/plain");
            Uri uri = getContentResolver().insert(
                    MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
            try (OutputStream os = getContentResolver().openOutputStream(uri)) {
                os.write(text.getBytes("UTF-8"));
            }
            toast("Log copied to Downloads and clipboard");
        } catch (Throwable t) {
            toast("Clipboard copy OK; Downloads export failed: " + t);
        }
    }

    private String readLog() {
        try (InputStream in = new FileInputStream(logFile)) {
            java.io.ByteArrayOutputStream buf = new java.io.ByteArrayOutputStream();
            byte[] chunk = new byte[8192];
            int n;
            while ((n = in.read(chunk)) > 0) buf.write(chunk, 0, n);
            return buf.toString("UTF-8");
        } catch (Throwable t) {
            return null;
        }
    }

    private boolean ready(String what) {
        if (nativeReady) return true;
        setText("Cannot run " + what + " - library not loaded:\n" + loadError);
        return false;
    }

    private void log(String text) {
        android.util.Log.i("pyrolinkvr", text);
        try (FileOutputStream fos = new FileOutputStream(logFile, true)) {
            String line = new SimpleDateFormat("MM-dd HH:mm:ss ", Locale.US)
                    .format(new Date()) + text + "\n";
            fos.write(line.getBytes("UTF-8"));
        } catch (Throwable ignored) {
        }
    }

    private void toast(String text) {
        runOnUiThread(() -> Toast.makeText(this, text, Toast.LENGTH_LONG).show());
    }

    private void show(String text) {
        setText(text);
    }

    private void setText(String text) {
        runOnUiThread(() -> output.setText(text));
    }

    private int dp(int value) {
        return (int) (value * getResources().getDisplayMetrics().density);
    }
}
