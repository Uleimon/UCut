package com.uleimon.ucut;

import java.io.BufferedInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.Charset;
import java.security.SecureRandom;
import java.util.Locale;

/**
 * Plays the clips stored on the tablet. The WebView's video player does not work reliably with videos handed over
 * through shouldInterceptRequest (it stops after a second or does not start), so offline videos come from this
 * tiny HTTP server on 127.0.0.1 with real seeking (Range requests). A random token keeps other apps out.
 */
final class LocalVideoServer {
    private static final Charset ASCII = Charset.forName("US-ASCII");
    private final OfflineStore store;
    private final String token;
    private ServerSocket server;

    LocalVideoServer(OfflineStore store) {
        this.store = store;
        byte[] b = new byte[16];
        new SecureRandom().nextBytes(b);
        StringBuilder sb = new StringBuilder();
        for (byte x : b) {
            sb.append(String.format(Locale.ROOT, "%02x", x));
        }
        token = sb.toString();
    }

    /** Base URL for the videos (ends with "/"), starts the server on first use. */
    synchronized String base() throws IOException {
        if (server == null || server.isClosed()) {
            server = new ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"));
            final ServerSocket s = server;
            Thread t = new Thread(new Runnable() {
                public void run() {
                    while (!s.isClosed()) {
                        try {
                            final Socket c = s.accept();
                            Thread w = new Thread(new Runnable() {
                                public void run() {
                                    handle(c);
                                }
                            });
                            w.setDaemon(true);
                            w.start();
                        } catch (IOException e) {
                            return;
                        }
                    }
                }
            }, "ucut-video");
            t.setDaemon(true);
            t.start();
        }
        return "http://127.0.0.1:" + server.getLocalPort() + "/v/" + token + "/";
    }

    private void handle(Socket c) {
        try {
            c.setSoTimeout(30000);
            InputStream in = new BufferedInputStream(c.getInputStream());
            String requestLine = line(in);
            String range = null;
            String h;
            while ((h = line(in)) != null && h.length() > 0) {
                int colon = h.indexOf(':');
                if (colon > 0 && h.substring(0, colon).trim().equalsIgnoreCase("range")) {
                    range = h.substring(colon + 1).trim();
                }
            }
            OutputStream out = c.getOutputStream();
            String[] parts = requestLine == null ? new String[0] : requestLine.split(" ");
            String prefix = "/v/" + token + "/";
            if (parts.length < 2 || !parts[1].startsWith(prefix)) {
                out.write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".getBytes(ASCII));
                return;
            }
            String id = parts[1].substring(prefix.length());
            int q = id.indexOf('?');
            if (q >= 0) {
                id = id.substring(0, q);
            }
            File f = id.matches("\\w+") ? store.video(id) : null;
            if (f == null || !f.isFile()) {
                out.write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".getBytes(ASCII));
                return;
            }
            long length = f.length();
            long start = 0;
            long end = length - 1;
            boolean partial = false;
            if (range != null && range.startsWith("bytes=")) {
                String[] r = range.substring(6).split(",")[0].split("-", 2);
                try {
                    if (r[0].trim().length() > 0) {
                        start = Long.parseLong(r[0].trim());
                        if (r.length > 1 && r[1].trim().length() > 0) {
                            end = Math.min(end, Long.parseLong(r[1].trim()));
                        }
                    } else if (r.length > 1 && r[1].trim().length() > 0) {
                        start = Math.max(0, length - Long.parseLong(r[1].trim())); // last n bytes
                    }
                    partial = true;
                } catch (NumberFormatException ignored) {
                }
            }
            if (start >= length || start > end) {
                out.write(("HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + length
                        + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").getBytes(ASCII));
                return;
            }
            long count = end - start + 1;
            StringBuilder head = new StringBuilder();
            head.append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            head.append("Content-Type: video/mp4\r\nAccept-Ranges: bytes\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\n");
            head.append("Content-Length: ").append(count).append("\r\n");
            if (partial) {
                head.append("Content-Range: bytes ").append(start).append('-').append(end).append('/').append(length).append("\r\n");
            }
            head.append("Connection: close\r\n\r\n");
            out.write(head.toString().getBytes(ASCII));
            if (parts[0].equals("HEAD")) {
                out.flush();
                return;
            }
            FileInputStream file = new FileInputStream(f);
            try {
                long skipped = 0;
                while (skipped < start) {
                    long n = file.skip(start - skipped);
                    if (n <= 0) {
                        break;
                    }
                    skipped += n;
                }
                byte[] buf = new byte[64 * 1024];
                long left = count;
                while (left > 0) {
                    int n = file.read(buf, 0, (int) Math.min(buf.length, left));
                    if (n < 0) {
                        break;
                    }
                    out.write(buf, 0, n);
                    left -= n;
                }
                out.flush();
            } finally {
                file.close();
            }
        } catch (IOException ignored) {
            // the player stopped reading (seeking, closed): normal
        } finally {
            try {
                c.close();
            } catch (IOException ignored) {
            }
        }
    }

    private static String line(InputStream in) throws IOException {
        StringBuilder sb = new StringBuilder();
        int b;
        while ((b = in.read()) >= 0) {
            if (b == '\n') {
                break;
            }
            if (b != '\r') {
                sb.append((char) b);
            }
            if (sb.length() > 8192) {
                break;
            }
        }
        return b < 0 && sb.length() == 0 ? null : sb.toString();
    }
}
