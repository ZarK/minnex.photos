"""Convert a copy-detection descriptor checkpoint to ONNX, and print the size and SHA-256 of the written file.

The ONNX file (opset 17) has one input `image` of shape [N, 3, H, W], float32, RGB, already normalised, with N free,
and one output `descriptor` of shape [N, D], float32, L2-normalised. When the checkpoint does not normalise its
output, the L2 normalisation is added to the exported graph. The written file is checked against the checkpoint: one
probe picture through ONNX's reference runtime must give the checkpoint's descriptor. The script reads local files only.

Models:
  copynce-vits-224  descriptor_vits_224.pth.tar of the CopyNCE project, 224 x 224; --source names a checkout of its
                    source, whose core package builds the model (build_copy_descriptor with the model settings of
                    core/configs/descriptor_default_config.yaml). The checkpoint is read with weights_only=True, and
                    every key must match the model, except the training loss's own temperature.
  sscd-disc-mixup   sscd_disc_mixup.torchscript.pt of the SSCD project, 320 x 320.

Usage (in the virtual environment of scripts/model-conversion/requirements-copy-descriptor.txt):
  python scripts/model-conversion/convert-copy-descriptor.py --model copynce-vits-224 \
      --checkpoint <folder>/descriptor_vits_224.pth.tar --source <CopyNCE checkout> --out <folder>/copynce-vits-224.onnx
  python scripts/model-conversion/convert-copy-descriptor.py --model sscd-disc-mixup \
      --checkpoint <folder>/sscd_disc_mixup.torchscript.pt --out <folder>/sscd-disc-mixup.onnx
"""
import argparse
import hashlib
import os
import sys

import numpy as np
import onnx
import torch
from onnx.reference import ReferenceEvaluator
from torch.nn import functional

INPUT_SIZES = {"copynce-vits-224": 224, "sscd-disc-mixup": 320}
OPSET = 17

# The learned temperature of the InfoNCE training loss (core/loss/infonce_loss.py), saved with the model weights.
# It takes no part in computing a descriptor. Every other key must match the model exactly.
TRAINING_LOSS_KEYS = {"infonce_log_scale"}


class Descriptor(torch.nn.Module):
    """One picture batch in, one descriptor per picture out, for a model that reads {"images": batch}."""

    def __init__(self, model: torch.nn.Module, normalise: bool) -> None:
        super().__init__()
        self.model = model
        self.normalise = normalise

    def forward(self, image: torch.Tensor) -> torch.Tensor:
        descriptor = self.model({"images": image})["feat"]
        return functional.normalize(descriptor, p=2.0, dim=1) if self.normalise else descriptor


class Normalised(torch.nn.Module):
    """A TorchScript model that reads the batch itself, with the L2 normalisation added."""

    def __init__(self, model: torch.nn.Module) -> None:
        super().__init__()
        self.model = model

    def forward(self, image: torch.Tensor) -> torch.Tensor:
        return functional.normalize(self.model(image), p=2.0, dim=1)


def exportable(model: torch.nn.Module, reads_dict: bool, normalise: bool) -> torch.nn.Module:
    """A TorchScript model is exported as script (a traced wrapper cannot call it); the others are traced."""
    if reads_dict:
        return Descriptor(model, normalise).eval()
    return torch.jit.script(Normalised(model).eval()) if normalise else model


class Settings(dict):
    """The model settings as the source reads them: a mapping whose keys are also attributes."""

    def __getattr__(self, name):
        try:
            return self[name]
        except KeyError as missing:
            raise AttributeError(name) from missing


def settings_of(value):
    if isinstance(value, dict):
        return Settings({key: settings_of(item) for key, item in value.items()})
    if isinstance(value, list):
        return [settings_of(item) for item in value]
    return value


def load_copynce(checkpoint: str, source: str) -> torch.nn.Module:
    import yaml

    # The model source, at the caller's revision.
    sys.path.insert(0, os.path.abspath(source))
    from core.models.build import build_copy_descriptor

    with open(os.path.join(source, "core", "configs", "descriptor_default_config.yaml"), encoding="utf-8") as file:
        settings = settings_of(yaml.safe_load(file))
    model = build_copy_descriptor(settings)
    saved = torch.load(checkpoint, map_location="cpu", weights_only=True)
    weights = saved["model"] if isinstance(saved, dict) and "model" in saved else saved
    weights = {key.replace("module.", "", 1) if key.startswith("module.") else key: value for key, value in weights.items()}
    loss_keys = sorted(TRAINING_LOSS_KEYS & weights.keys())
    result = model.load_state_dict({key: value for key, value in weights.items() if key not in TRAINING_LOSS_KEYS}, strict=False)
    if result.missing_keys or result.unexpected_keys:
        sys.exit(f"The checkpoint does not match the model: missing {result.missing_keys}, unexpected {result.unexpected_keys}.")
    if loss_keys:
        print(f"Left out of the model: {loss_keys} (the training loss's own parameters; the descriptor does not read them).")
    return model


def load(model_id: str, checkpoint: str, source: str | None) -> tuple[torch.nn.Module, bool]:
    if model_id == "copynce-vits-224":
        if not source:
            sys.exit("--source is required for copynce-vits-224.")
        return load_copynce(checkpoint, source), True
    return torch.jit.load(checkpoint, map_location="cpu"), False


def probe(size: int, rows: int = 2) -> torch.Tensor:
    """A fixed smooth picture batch in the normalised range, different in each row and channel."""
    y, x = torch.meshgrid(torch.arange(size, dtype=torch.float32), torch.arange(size, dtype=torch.float32), indexing="ij")
    planes = [
        torch.sin(0.071 * x + 0.9 * channel + 1.7 * row) + torch.cos(0.043 * y - 0.6 * channel + 0.8 * row)
        for row in range(rows)
        for channel in range(3)
    ]
    return torch.stack(planes).reshape(rows, 3, size, size)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--model", required=True, choices=sorted(INPUT_SIZES))
    parser.add_argument("--checkpoint", required=True)
    parser.add_argument("--source")
    parser.add_argument("--out", required=True)
    arguments = parser.parse_args()

    torch.manual_seed(0)
    model, reads_dict = load(arguments.model, arguments.checkpoint, arguments.source)
    model.eval()
    size = INPUT_SIZES[arguments.model]
    picture = probe(size)
    with torch.no_grad():
        raw = model({"images": picture})["feat"] if reads_dict else model(picture)
        normalised = bool(torch.allclose(raw.norm(dim=1), torch.ones(raw.shape[0]), atol=1e-4))
        wrapper = exportable(model, reads_dict, normalise=not normalised)
        expected = wrapper(picture).numpy()
        torch.onnx.export(
            wrapper,
            (picture,),
            arguments.out,
            opset_version=OPSET,
            input_names=["image"],
            output_names=["descriptor"],
            dynamic_axes={"image": {0: "batch"}, "descriptor": {0: "batch"}},
            do_constant_folding=True,
            dynamo=False,
        )

    # The exporter can leave the descriptor width as a symbol; it is fixed by the model, so the file states it.
    dimension = expected.shape[1]
    exported = onnx.load(arguments.out)
    width = exported.graph.output[0].type.tensor_type.shape.dim[1]
    if width.dim_param:
        width.ClearField("dim_param")
        width.dim_value = dimension
        onnx.save(exported, arguments.out)
    onnx.checker.check_model(exported)
    inputs = [(value.name, [dim.dim_param or dim.dim_value for dim in value.type.tensor_type.shape.dim]) for value in exported.graph.input]
    outputs = [(value.name, [dim.dim_param or dim.dim_value for dim in value.type.tensor_type.shape.dim]) for value in exported.graph.output]
    if inputs != [("image", ["batch", 3, size, size])] or len(outputs) != 1 or outputs[0][0] != "descriptor":
        sys.exit(f"The exported graph has inputs {inputs} and outputs {outputs}.")
    if outputs[0][1] != ["batch", dimension]:
        sys.exit(f"The exported output has shape {outputs[0][1]}, expected [batch, {dimension}].")

    # The exported graph must give the checkpoint's descriptors: one probe picture through ONNX's reference runtime.
    (actual,) = ReferenceEvaluator(exported).run(None, {"image": picture[:1].numpy()})
    cosine = float(np.dot(actual[0], expected[0]) / (np.linalg.norm(actual[0]) * np.linalg.norm(expected[0])))
    if cosine < 0.9999 or abs(float(np.linalg.norm(actual[0])) - 1.0) > 1e-3:
        sys.exit(f"The exported graph gives another descriptor than the checkpoint (cosine {cosine:.6f}).")

    with open(arguments.out, "rb") as file:
        digest = hashlib.sha256(file.read()).hexdigest()
    added = "" if normalised else ", L2 normalisation added"
    print(f"{arguments.out}: {os.path.getsize(arguments.out)} bytes, sha256 {digest}, descriptor dimension {dimension}{added}")


if __name__ == "__main__":
    main()
