"""Convert a model file to float16 for the graphics adapter, and print its size and SHA-256 for the model catalog.

The weights and the computation become float16; the inputs and outputs stay float32, so the engine feeds the
converted file as it feeds the original. The conversion is ONNX Runtime 1.22.0's float16 converter
(float16.py, copied unchanged from onnxruntime/transformers under its MIT licence) with onnx 1.22.0. The engine runs a
converted file only on the graphics adapter, checked there against the original on the CPU.

Usage (in the virtual environment of scripts/model-conversion/requirements.txt):
  python scripts/model-conversion/convert-float16.py <models root>/vit-base-sensitivity-detector/model.onnx <models root>/vit-base-sensitivity-detector/model.fp16.onnx
"""
import hashlib
import os
import sys

import onnx

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from float16 import convert_float_to_float16  # noqa: E402


def main() -> None:
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    source, target = sys.argv[1], sys.argv[2]
    converted = convert_float_to_float16(onnx.load(source), keep_io_types=True)
    onnx.save(converted, target)
    with open(target, "rb") as file:
        digest = hashlib.sha256(file.read()).hexdigest()
    print(f"{target}: {os.path.getsize(target)} bytes, sha256 {digest}")


if __name__ == "__main__":
    main()
