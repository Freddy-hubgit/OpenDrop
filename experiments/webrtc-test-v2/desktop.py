import sys
from pathlib import Path
from PySide6.QtCore import QUrl
from PySide6.QtWidgets import QApplication, QFileDialog
from PySide6.QtWebEngineWidgets import QWebEngineView

app = QApplication(sys.argv)
view = QWebEngineView()
view.resize(1000, 850)
view.setWindowTitle('OpenDrop – WebRTC-Dateitest V2')
folder = Path.home() / 'Downloads' / 'OpenDrop-WebRTC-Test'
folder.mkdir(parents=True, exist_ok=True)
def download(req):
    name = Path(req.suggestedFileName()).name or 'Datei'
    target, _ = QFileDialog.getSaveFileName(view, 'Empfangene Datei speichern', str(folder / name))
    if not target:
        req.cancel()
        return
    p = Path(target)
    req.setDownloadDirectory(str(p.parent))
    req.setDownloadFileName(p.name)
    req.accept()
view.page().profile().downloadRequested.connect(download)
view.setUrl(QUrl('http://127.0.0.1:5181/'))
view.show()
sys.exit(app.exec())
