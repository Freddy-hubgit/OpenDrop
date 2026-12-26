#!/usr/bin/env python3
"""OpenDrop Linux desktop wrapper. Requires PySide6 (Qt WebEngine)."""
import html
import sys
from pathlib import Path
from PySide6.QtCore import QProcess, QTimer, QUrl
from PySide6.QtGui import QDesktopServices, QIcon
from PySide6.QtWidgets import QApplication, QMainWindow
from PySide6.QtWebEngineCore import QWebEnginePage
from PySide6.QtWebEngineWidgets import QWebEngineView

PORT = 5180
URL = f"http://127.0.0.1:{PORT}/owner"
SERVER = Path(__file__).resolve().parent / "OpenDrop.Server"


class LocalPage(QWebEnginePage):
    def acceptNavigationRequest(self, url, kind, is_main_frame):
        if not is_main_frame:
            return True
        if (url.scheme() == "http" and url.host() == "127.0.0.1" and url.port() == PORT
                or url.scheme() in ("about", "data")):
            return True
        if (kind == QWebEnginePage.NavigationType.NavigationTypeLinkClicked
                and url.scheme() in ("http", "https")):
            QDesktopServices.openUrl(url)
        return False


def normal_shutdown(ready, exit_code, exit_status):
    return ready and exit_code == 0 and exit_status == QProcess.ExitStatus.NormalExit


class OpenDropWindow(QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("OpenDrop")
        self.setMinimumSize(680, 480)
        self.resize(1200, 800)
        self.ready = self.closing = False
        self.output = ""
        self.browser = QWebEngineView(self)
        self.browser.setPage(LocalPage(self.browser))
        self.browser.page().newWindowRequested.connect(self.open_new_window)
        self.setCentralWidget(self.browser)
        self.show_status("OpenDrop wird gestartet …")
        self.server = QProcess(self)
        self.server.setProcessChannelMode(QProcess.ProcessChannelMode.MergedChannels)
        self.server.readyReadStandardOutput.connect(self.read_output)
        self.server.errorOccurred.connect(self.server_error)
        self.server.finished.connect(self.server_finished)
        QTimer.singleShot(100, self.start_server)

    def open_new_window(self, request):
        url = request.requestedUrl()
        if request.isUserInitiated() and url.scheme() in ("http", "https"):
            QDesktopServices.openUrl(url)

    def show_status(self, message):
        self.browser.setHtml(f"""<html><body style="background:#101923;color:#edf3f9;
          font-family:sans-serif;padding:40px"><h1>OpenDrop</h1>
          <pre style="white-space:pre-wrap">{html.escape(message)}</pre></body></html>""")

    def start_server(self):
        if not SERVER.is_file():
            self.show_status(f"Server-Datei fehlt:\n{SERVER}")
            return
        self.server.setWorkingDirectory(str(SERVER.parent))
        self.server.start(str(SERVER), [])
        QTimer.singleShot(25000, self.check_startup)

    def check_startup(self):
        if not self.ready and not self.closing:
            self.show_status("Der Server ist noch nicht erreichbar.\n\n" + self.output[-5000:])

    def read_output(self):
        output = bytes(self.server.readAllStandardOutput()).decode("utf-8", errors="replace")
        self.output = (self.output + output)[-16000:]
        if not self.ready and f"Now listening on: http://127.0.0.1:{PORT}" in self.output:
            self.ready = True
            self.browser.setUrl(QUrl(URL))

    def server_error(self, error):
        if not self.closing:
            self.show_status("Serverfehler:\n" + self.server.errorString())

    def server_finished(self, exit_code, exit_status):
        if self.closing:
            self.close()
            return
        if normal_shutdown(self.ready, exit_code, exit_status):
            self.close()
            return
        self.ready = False
        self.show_status(f"Server beendet (Code {exit_code}).\n\n" + self.output[-5000:])

    def closeEvent(self, event):
        if self.server.state() == QProcess.ProcessState.NotRunning:
            event.accept()
            return
        event.ignore()
        if self.closing:
            return
        self.closing = True
        self.show_status("OpenDrop wird beendet … Die WLAN-Verbindung wird gegebenenfalls wiederhergestellt.")
        self.server.terminate()
        QTimer.singleShot(100000, self.force_shutdown_if_needed)

    def force_shutdown_if_needed(self):
        if self.closing and self.server.state() != QProcess.ProcessState.NotRunning:
            self.server.kill()


if __name__ == "__main__":
    app = QApplication(sys.argv)
    app.setApplicationName("OpenDrop")
    app.setDesktopFileName("opendrop")
    icon = Path.home() / ".local/share/icons/hicolor/256x256/apps/opendrop.png"
    app.setWindowIcon(QIcon(str(icon)) if icon.is_file() else QIcon.fromTheme("folder-download"))
    window = OpenDropWindow()
    window.showMaximized()
    sys.exit(app.exec())

