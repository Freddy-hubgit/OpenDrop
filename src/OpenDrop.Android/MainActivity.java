package io.opendrop.mobile;

import android.app.Activity;
import android.content.Intent;
import android.database.Cursor;
import android.net.Uri;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.os.Bundle;
import android.provider.OpenableColumns;
import android.text.InputType;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URI;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.X509TrustManager;

public final class MainActivity extends Activity {
    private static final int PICK_FILE = 1;
    private static final long FILE_LIMIT = 100L * 1024 * 1024;
    private static final Pattern INVITATION = Pattern.compile("pair=([0-9a-fA-F]{64})(?:&pin=([0-9a-fA-F]{64}))?");
    private EditText link;
    private TextView status;
    private Button choose;
    private Button send;
    private Uri selected;
    private boolean sending;
    private NsdManager.DiscoveryListener discovery;
    private Button scan;
    private TextView scanStatus;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        int padding = Math.round(24 * getResources().getDisplayMetrics().density);
        content.setPadding(padding, padding, padding, padding);
        TextView title = new TextView(this);
        title.setText("OpenDrop");
        title.setTextSize(32);
        content.addView(title);
        TextView instructions = new TextView(this);
        instructions.setText("Füge die Windows-Einladung aus OpenDrop ein und wähle eine Datei.");
        content.addView(instructions);
        link = new EditText(this);
        link.setHint("HTTPS-Einladungslink");
        link.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        link.setSingleLine();
        link.setSaveEnabled(false);
        content.addView(link);
        choose = new Button(this);
        choose.setText("Datei auswählen");
        choose.setOnClickListener(v -> {
            Intent picker = new Intent(Intent.ACTION_OPEN_DOCUMENT);
            picker.addCategory(Intent.CATEGORY_OPENABLE);
            picker.setType("*/*");
            startActivityForResult(picker, PICK_FILE);
        });
        content.addView(choose);
        send = new Button(this);
        send.setText("An Windows senden");
        send.setEnabled(false);
        send.setOnClickListener(v -> sendFile());
        content.addView(send);
        status = new TextView(this);
        content.addView(status);
        scan = new Button(this);
        scan.setText("Quick-Share-Erkennung testen");
        scan.setOnClickListener(v -> scanQuickShare());
        content.addView(scan);
        scanStatus = new TextView(this);
        content.addView(scanStatus);
        ScrollView scroll = new ScrollView(this);
        scroll.addView(content);
        setContentView(scroll);
    }

    private void scanQuickShare() {
        NsdManager manager = getSystemService(NsdManager.class);
        scan.setEnabled(false);
        scanStatus.setText("Suche 15 Sekunden nach Quick-Share-Ankündigungen im WLAN …");
        class Scanner implements NsdManager.DiscoveryListener {
            private boolean foundService;
            private boolean resolving;
            private boolean foundOpenDrop;

            @Override public void onDiscoveryStarted(String type) { }
            @Override public void onDiscoveryStopped(String type) { }
            @Override public void onServiceLost(NsdServiceInfo info) { }
            @Override public void onStopDiscoveryFailed(String type, int code) { }
            @Override public void onStartDiscoveryFailed(String type, int code) {
                runOnUiThread(() -> {
                    if (discovery != this) return;
                    discovery = null;
                    scanStatus.setText("Android konnte die WLAN-Suche nicht starten (Code " + code + ").");
                    scan.setEnabled(true);
                });
            }

            @Override public void onServiceFound(NsdServiceInfo info) {
                runOnUiThread(() -> {
                    if (discovery != this) return;
                    foundService = true;
                    if (resolving || foundOpenDrop) return;
                    resolving = true;
                    manager.resolveService(info, new NsdManager.ResolveListener() {
                        @Override public void onResolveFailed(NsdServiceInfo service, int code) {
                            runOnUiThread(() -> resolving = false);
                        }
                        @Override public void onServiceResolved(NsdServiceInfo service) {
                            byte[] encoded = service.getAttributes().get("n");
                            String device = "";
                            if (encoded != null) {
                                try {
                                    byte[] raw = android.util.Base64.decode(encoded, android.util.Base64.URL_SAFE);
                                    int length = raw.length > 17 ? raw[17] & 255 : 0;
                                    if (length > 0 && raw.length >= 18 + length)
                                        device = new String(raw, 18, length, StandardCharsets.UTF_8);
                                } catch (IllegalArgumentException ignored) { }
                            }
                            String name = device;
                            runOnUiThread(() -> {
                                resolving = false;
                                if (discovery != Scanner.this) return;
                                if (name.startsWith("OpenDrop ")) {
                                    foundOpenDrop = true;
                                    scanStatus.setText("OpenDrop-Ankündigung gefunden: " + name);
                                }
                            });
                        }
                    });
                });
            }

            void finish() {
                if (discovery != this) return;
                stopScan();
                if (!foundOpenDrop) {
                    scanStatus.setText(foundService
                        ? "Quick-Share-Dienst gefunden, aber kein OpenDrop-Eintrag aufgelöst."
                        : "Keine Quick-Share-Ankündigung im WLAN gefunden.");
                }
            }

            void start() {
                manager.discoverServices("_FC9F5ED42C8A._tcp.", NsdManager.PROTOCOL_DNS_SD, this);
                scan.postDelayed(this::finish, 15000);
            }
        }
        Scanner scanner = new Scanner();
        discovery = scanner;
        scanner.start();
    }

    private void stopScan() {
        NsdManager.DiscoveryListener active = discovery;
        discovery = null;
        if (active == null) return;
        try { getSystemService(NsdManager.class).stopServiceDiscovery(active); }
        catch (IllegalArgumentException ignored) { }
        scan.setEnabled(true);
    }

    @Override protected void onDestroy() {
        stopScan();
        super.onDestroy();
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request != PICK_FILE || result != RESULT_OK || data == null || data.getData() == null) return;
        selected = data.getData();
        status.setText("Datei ausgewählt.");
        send.setEnabled(true);
    }

    private void sendFile() {
        if (sending || selected == null) return;
        final URI address;
        final String token;
        final byte[] pin;
        try {
            address = URI.create(link.getText().toString().trim());
            Matcher invitation = INVITATION.matcher(address.getRawFragment() == null ? "" : address.getRawFragment());
            if (!"https".equalsIgnoreCase(address.getScheme()) || address.getHost() == null ||
                address.getUserInfo() != null || address.getRawQuery() != null ||
                !(address.getRawPath().isEmpty() || "/".equals(address.getRawPath())) ||
                !invitation.matches()) throw new IllegalArgumentException();
            token = invitation.group(1).toUpperCase(java.util.Locale.ROOT);
            pin = invitation.group(2) == null ? null : decodeHex(invitation.group(2));
        } catch (IllegalArgumentException error) {
            status.setText("Bitte die vollständige HTTPS-Einladung aus OpenDrop einfügen.");
            return;
        }
        Uri file = selected;
        sending = true;
        choose.setEnabled(false);
        send.setEnabled(false);
        status.setText("Übertragung läuft …");
        new Thread(() -> {
            String result;
            try {
                result = upload(address, token, pin, file);
            } catch (javax.net.ssl.SSLException error) {
                result = "Das Zertifikat konnte nicht geprüft werden. Kopiere eine neue Einladung direkt vom PC.";
            } catch (Exception error) {
                result = "Übertragung fehlgeschlagen. Prüfe, ob beide Geräte im selben WLAN sind und OpenDrop läuft.";
            }
            String message = result;
            runOnUiThread(() -> {
                if (isDestroyed()) return;
                sending = false;
                choose.setEnabled(true);
                send.setEnabled(true);
                status.setText(message);
            });
        }, "OpenDrop upload").start();
    }

    private String upload(URI address, String token, byte[] pin, Uri file) throws Exception {
        String name = null;
        long size = -1;
        try (Cursor metadata = getContentResolver().query(file,
            new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE}, null, null, null)) {
            if (metadata != null && metadata.moveToFirst()) {
                name = metadata.getString(0);
                if (!metadata.isNull(1)) size = metadata.getLong(1);
            }
        }
        if (name == null || name.isEmpty()) return "Der Dateiname konnte nicht gelesen werden.";
        if (size > FILE_LIMIT) return "Maximal 100 MiB pro Datei.";

        String query = URLEncoder.encode(name, StandardCharsets.UTF_8.name());
        URI endpoint = URI.create("https://" + address.getRawAuthority() + "/api/upload?name=" + query);
        HttpsURLConnection connection = (HttpsURLConnection) endpoint.toURL().openConnection();
        try {
            if (pin != null) connection.setSSLSocketFactory(pinnedContext(pin).getSocketFactory());
            connection.setInstanceFollowRedirects(false);
            connection.setRequestMethod("POST");
            connection.setConnectTimeout(10000);
            connection.setReadTimeout(310000);
            connection.setRequestProperty("Authorization", "Bearer " + token);
            connection.setRequestProperty("Content-Type", "application/octet-stream");
            connection.setDoOutput(true);
            if (size >= 0) connection.setFixedLengthStreamingMode(size);
            else connection.setChunkedStreamingMode(65536);
            try (InputStream input = getContentResolver().openInputStream(file)) {
                if (input == null) return "Die Datei konnte nicht geöffnet werden.";
                try (OutputStream output = connection.getOutputStream()) {
                    long uploaded = 0;
                    byte[] buffer = new byte[65536];
                    for (int count; (count = input.read(buffer)) != -1; ) {
                        uploaded += count;
                        if (uploaded > FILE_LIMIT) {
                            connection.disconnect();
                            return "Maximal 100 MiB pro Datei.";
                        }
                        output.write(buffer, 0, count);
                    }
                }
            }
            int code = connection.getResponseCode();
            if (code == 201) return name + " wurde vom PC empfangen.";
            if (code == 400) return "Der PC hat den Dateinamen oder die Anfrage abgelehnt.";
            if (code == 401 || code == 404)
                return "Die Einladung ist abgelaufen oder der PC ist nicht im WLAN sichtbar.";
            if (code == 413) return "Maximal 100 MiB pro Datei.";
            if (code == 429) return "Auf dem PC läuft bereits eine Übertragung.";
            return "OpenDrop meldet HTTP " + code + ".";
        } finally {
            connection.disconnect();
        }
    }

    private static byte[] decodeHex(String hex) {
        byte[] bytes = new byte[hex.length() / 2];
        for (int i = 0; i < bytes.length; i++) bytes[i] = (byte) Integer.parseInt(hex.substring(i * 2, i * 2 + 2), 16);
        return bytes;
    }

    private static SSLContext pinnedContext(byte[] pin) throws Exception {
        SSLContext context = SSLContext.getInstance("TLS");
        context.init(null, new javax.net.ssl.TrustManager[]{ new X509TrustManager() {
            @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            @Override public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                throw new CertificateException("Client certificate not supported");
            }
            @Override public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                if (chain == null || chain.length == 0) throw new CertificateException("Missing server certificate");
                chain[0].checkValidity();
                try {
                    byte[] digest = MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded());
                    if (!MessageDigest.isEqual(pin, digest)) throw new CertificateException("Certificate pin mismatch");
                } catch (java.security.NoSuchAlgorithmException error) {
                    throw new CertificateException(error);
                }
            }
        }}, null);
        return context;
    }
}
