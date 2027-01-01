"""Download the two unmodified ONNX models pinned by RapidOCR 3.10.0."""

from hashlib import sha256
from pathlib import Path
from urllib.request import urlopen

root = Path(__file__).resolve().parents[1] / "client"
models = {
    "det/PP-OCRv6_det_small.onnx": (
        "det.onnx",
        "090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f",
    ),
    "rec/PP-OCRv6_rec_small.onnx": (
        "ocr.onnx",
        "6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884",
    ),
}
sources = [
    "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/",
    "https://modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/",
]
for path, (name, expected) in models.items():
    target = root / name
    if target.exists() and sha256(target.read_bytes()).hexdigest() == expected:
        continue
    for base in sources:
        try:
            with urlopen(base + "onnx/PP-OCRv6/" + path, timeout=60) as response:
                data = response.read()
            if sha256(data).hexdigest() != expected:
                raise ValueError("Unexpected SHA256")
        except (OSError, ValueError) as error:
            print(f"{name}: {error}")
            continue
        target.write_bytes(data)
        break
    else:
        raise SystemExit(f"Cannot obtain verified {name}")
