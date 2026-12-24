"""Download the two unmodified ONNX models pinned by RapidOCR 3.4.5."""

from hashlib import sha256
from pathlib import Path
from urllib.request import urlopen

root = Path(__file__).resolve().parents[1] / "client"
models = {
    "det/ch_PP-OCRv5_mobile_det.onnx": (
        "det.onnx",
        "4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae",
    ),
    "rec/ch_PP-OCRv5_rec_mobile_infer.onnx": (
        "ocr.onnx",
        "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5",
    ),
}
sources = [
    "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.4.0/",
    "https://huggingface.co/pitapo/rapidocr/resolve/main/",
]
for path, (name, expected) in models.items():
    target = root / name
    if target.exists() and sha256(target.read_bytes()).hexdigest() == expected:
        continue
    for base in sources:
        try:
            with urlopen(base + "onnx/PP-OCRv5/" + path, timeout=60) as response:
                data = response.read(24 * 1024 * 1024)
            if sha256(data).hexdigest() != expected:
                raise ValueError("Unexpected SHA256")
        except (OSError, ValueError) as error:
            print(f"{name}: {error}")
            continue
        target.write_bytes(data)
        break
    else:
        raise SystemExit(f"Cannot obtain verified {name}")
