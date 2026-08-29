# GrainMend RTX 4090 and Local AI Notes

Status: implementation notes after Windows source review.

## Current pipeline

GrainMend is already implemented on Windows. The native path is:

1. Build a detection image from the developed frame or the selected ROI.
2. Find dust and scratch candidates with morphology, local noise, and scratch-angle passes.
3. Classify connected components.
4. Let the user review automatic or guided proposals.
5. Persist accepted regions as non-destructive Defects edits.

The Windows engine already has a D3D11 DirectCompute accelerator. GPU morphology and scratch-angle
helpers are useful for GrainMend; other GPU kernels cover tone, film scan denoise, film look,
texture, preview encode, and related stages.

## Why noisy scans over-trigger

- Whole-frame automatic detection is very sensitive if launched at the top of the review slider.
- Micro-speck detection is useful in guided mode, but it can confuse dense film grain and scanner
  noise with real dust when enabled for whole-frame auto by default.
- No holdout-validated scanner noise profile is bundled, so the detector cannot automatically
  adapt to a specific noisy scanner/resolution/bit-depth setup.
- Whole-frame legacy repair detects on a capped analysis image and projects the mask back to the
  full-resolution image. This is fast, but noisy high-resolution scans make small defects and grain
  harder to separate.

## Applied default policy

Automatic starts from a conservative sensitivity:

- `GrainMendSensitivity.AutomaticDefault = 3.35`
- This maps to dust sensitivity `0.5` and scratch sensitivity `0.6`.
- Automatic micro-specks are disabled by default.

Guided remains aggressive:

- `GrainMendSensitivity.GuidedDefault = 6.0`
- Guided micro-specks remain enabled by default, because the user has already pointed to a smaller
  region.

## RTX 4090 usage

The preferred baseline is still D3D11, not CUDA-only processing. On an RTX 4090 workstation, use:

```powershell
$env:NEGA_GPU_ADAPTER = "nvidia"
$env:NEGA_GPU_TIMING = "1"
$env:NEGAFLOW_GRAIN_MEND_TRACE = "1"
```

For A/B diagnosis:

```powershell
$env:NEGA_GPU = "0"
```

Useful optional gates already present in the source:

- `NEGA_GPU_MORPHOLOGY=0` disables GPU morphology when isolating quality or driver issues.
- `NEGA_GPU_TEXTURE_GRAIN=1`, `NEGA_GPU_AREA_AVERAGE=1`, and `NEGA_GPU_MIP_HALVE=1` opt into
  experimental kernels that are not always faster end to end.

## Implemented AI proposal path

The Windows shell now has an optional ONNX Runtime DirectML proposal path for GrainMend. It is
off by default and only replaces the native proposal when a configured ONNX model returns a valid
mask. The accepted repair region remains a reviewable GrainMend/Defects edit.

Runtime switches:

```powershell
$env:NEGAFLOW_GRAIN_MEND_AI = "1"
$env:NEGAFLOW_GRAIN_MEND_AI_MODEL = "D:\models\grainmend-mask.onnx"
$env:NEGAFLOW_GRAIN_MEND_AI_LONG_EDGE = "1024"
$env:NEGAFLOW_GRAIN_MEND_AI_THRESHOLD = "0.50"
$env:NEGAFLOW_GRAIN_MEND_AI_DEVICE = "0"
```

Optional compatibility switches:

- `NEGAFLOW_GRAIN_MEND_AI_INPUT` overrides the ONNX input name when a model has several inputs.
- `NEGAFLOW_GRAIN_MEND_AI_LAYOUT=NHWC` selects NHWC input layout; the default is NCHW.

DirectML notes:

- ONNX Runtime DirectML uses DirectX 12 and is the best first GPU backend for this WinUI app.
- The DirectML session uses sequential execution and disables memory patterns, matching ONNX
  Runtime's DirectML requirements.
- Inference calls on a cached model session are serialized because the DirectML execution provider
  does not support concurrent `Run` calls on one session.

TensorRT remains a later RTX-only acceleration tier. It should come after a real GrainMend
segmentation/restoration ONNX model is selected and the DirectML quality gate is stable.
