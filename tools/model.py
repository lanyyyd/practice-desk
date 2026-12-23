"""Fetch the pinned recognition model from the RapidOCR distribution."""
import hashlib
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

root = Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory() as tmp:
    subprocess.check_call([sys.executable, "-m", "pip", "download", "--no-deps",
                           "--only-binary=:all:", "-d", tmp, "rapidocr_onnxruntime==1.4.4"])
    wheel = next(Path(tmp).glob("*.whl"))
    if hashlib.sha256(wheel.read_bytes()).hexdigest() != "971d7d5f223a7a808662229df1ef69893809d8457d834e6373d3854bc1782cbf":
        raise RuntimeError("Unexpected model distribution")
    with zipfile.ZipFile(wheel) as z:
        (root / "client/ocr.onnx").write_bytes(z.read("rapidocr_onnxruntime/models/ch_PP-OCRv4_rec_infer.onnx"))
