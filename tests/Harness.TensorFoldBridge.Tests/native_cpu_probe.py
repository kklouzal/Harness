"""Append after launcher source, then execute inside its real TensorFold image.

Only CPU preprocessing is used. No model weights, GPU encoder, prefill, or
generation are initialized. The initialized native App supplies the independent
generation-preparation oracle; this probe is also reusable in the built image.
"""
import base64
from copy import deepcopy
from dataclasses import replace
import io
from pathlib import Path
from types import SimpleNamespace

import av
import numpy as np
from PIL import Image
from tensorfold.cuda.server import App
from tensorfold.server.errors import RequestError
from tensorfold.vision.images import DEFAULT_LIMITS
from tensorfold.vision.qwen_processing import QwenImageProcessor
from tensorfold.vision.qwen_cuda import IMAGE_TOKENS, TOKENS_PER_IMAGE, QwenCudaVision

model_dir = Path("/root/.cache/huggingface/hub/models--TensorFold--Qwen3.8-Flash-Next-MLX-4bit-MTP/snapshots/2b170fa6309d5d1ee380b35636075fac7945f286")
processor = QwenImageProcessor.from_directory(model_dir)


class CpuVision:
    allow_urls = False
    videos = True
    image_limits = replace(DEFAULT_LIMITS, max_images=50,
                           max_total_encoded_bytes=64 * 1024 * 1024,
                           max_total_pixels=128 * 1024 * 1024)
    frontend = processor
    image_tokens = IMAGE_TOKENS

    def prepare(self, *args, **kwargs):
        # This native method converts processed image patches on the CPU only;
        # its encode method (which uses the CUDA tower) is never invoked.
        return QwenCudaVision.prepare(self, *args, **kwargs)

    def video_size(self, *args):
        return processor.video_size(*args)


def forbid_gpu(*args, constraint=None, **kwargs):
    raise AssertionError("probe attempted GPU generation")


app = App(SimpleNamespace(vision=CpuVision(), eos=[processor.tokenizer.eos_token_id], generate=forbid_gpu),
          model_dir, "Qwen3.8-Flash-Next", default_thinking=True, context_window=262144,
          vision_max_images=50)
capabilities, template_sha256, provenance = capability_metadata(app)
assert capabilities["reasoning_efforts"] == sorted(app.template.efforts)
assert capabilities["thinking_control"] == {
    "keyword": "enable_thinking", "on_value": True, "off_value": False, "top_level": False,
}
assert template_sha256 is not None, "active native template fingerprint could not be verified"
assert provenance["template_identity"] == "equivalent_active_compilation"
assert provenance["tokenizer_identity"] == "runtime_serialization"
for unknown in ("reasoning_replay_field", "preserve_reasoning", "reasoning_with_tools"):
    assert unknown not in capabilities, f"unproved {unknown} metadata was advertised"
print(json.dumps({"native_capability_metadata": capabilities,
                  "chat_template_sha256": template_sha256, "provenance": provenance,
                  "gpu_generation": False}))

tool = {"type": "function", "function": {"name": "harness_probe",
        "parameters": {"type": "object", "properties": {"value": {"type": "string"}}}}}
requests = [
    {"messages": [{"role": "system", "content": "Use tools when asked."},
                  {"role": "user", "content": "Hello UTF-8: café 🦊"}]},
    {"messages": [{"role": "user", "content": "Call the probe."}],
     "tools": [tool], "tool_choice": "required", "parallel_tool_calls": False,
     "reasoning_effort": "high", "chat_template_kwargs": {"enable_thinking": False}},
    {"messages": [{"role": "user", "content": "Call the probe."},
                  {"role": "assistant", "content": None,
                   "tool_calls": [{"id": "call1", "type": "function",
                                   "function": {"name": "harness_probe", "arguments": '{"value":"ok"}'}}]},
                  {"role": "tool", "tool_call_id": "call1", "content": "ok"}],
     "tools": [tool], "reasoning_effort": "high", "thinking_budget": 32},
]
png = io.BytesIO()
Image.new("RGB", (64, 64), (17, 83, 129)).save(png, format="PNG")
requests.append({"messages": [{"role": "user", "content": [
    {"type": "text", "text": "Describe this image."},
    {"type": "image_url", "image_url": {"url": "data:image/png;base64," + base64.b64encode(png.getvalue()).decode()}}]}]})
mp4 = io.BytesIO()
with av.open(mp4, mode="w", format="mp4") as container:
    stream = container.add_stream("libx264", rate=2)
    stream.width = stream.height = 64
    stream.pix_fmt = "yuv420p"
    for index in range(4):
        frame = av.VideoFrame.from_ndarray(np.full((64, 64, 3), index * 40, dtype=np.uint8), format="rgb24")
        for packet in stream.encode(frame):
            container.mux(packet)
    for packet in stream.encode():
        container.mux(packet)
requests.append({"messages": [{"role": "user", "content": [
    {"type": "text", "text": "Describe this video."},
    {"type": "video_url", "video_url": {"url": "data:video/mp4;base64," + base64.b64encode(mp4.getvalue()).decode()}}]}]})
has_grammar = importlib.util.find_spec("xgrammar") is not None
if has_grammar:
    requests.append({"messages": [{"role": "user", "content": "Return answer ok."}],
                     "chat_template_kwargs": {"enable_thinking": False},
                     "response_format": {"type": "json_schema", "json_schema": {"name": "probe",
                         "strict": True, "schema": {"type": "object", "properties": {
                             "answer": {"type": "string", "const": "ok"}},
                             "required": ["answer"], "additionalProperties": False}}}})
results = []
for index, request in enumerate(requests):
    request = {"model": app.served, "max_tokens": 1, **request}
    # Independent inputs: neither native nor bridge preparation may warm or
    # normalize a shared nested message into the other's oracle.
    prepared = app.prepare(deepcopy(request), True)
    counted = count_request(app, {**deepcopy(request), "return_tokens": True}, RequestError,
                            capabilities, chat_template_sha256=template_sha256, provenance=provenance)
    assert counted["tokens"] == prepared.prompt, f"case {index}: count/native prompt mismatch"
    assert counted["chat_template_sha256"] == template_sha256
    assert counted["capabilities"] == capabilities
    # Small context is intentional: native rejects; count remains exact, while
    # original app state and metadata are untouched by the count operation.
    small = App(app.engine, model_dir, app.served, default_thinking=True,
                context_window=8, vision_max_images=50)
    try:
        small.prepare(deepcopy(request), True)
    except RequestError:
        pass
    else:
        raise AssertionError("native unexpectedly admitted an over-context prompt")
    too_large = count_request(small, deepcopy(request), RequestError)
    assert too_large["count"] == len(prepared.prompt)
    assert small.effective_context_window == 8
    results.append({"case": index, "count": counted["count"], "over_context_count": too_large["count"],
                    "thinking": prepared.thinking, "thinking_budget": prepared.think_budget})
assert results[1]["thinking"] is False, "explicit switch did not override reasoning effort"
failure_checks = 0
for invalid in (
    {"model": app.served, "messages": [{"role": "user", "content": [{"type": "input_audio", "input_audio": {"data": "AA==", "format": "wav"}}]}]},
    {"model": app.served, "messages": [{"role": "user", "content": [{"type": "image_url", "image_url": {"url": "data:image/png;base64,invalid"}}]}]},
    {"model": app.served, "messages": [{"role": "user", "content": [{"type": "video_url", "video_url": {"url": "file:///etc/passwd"}}]}]},
):
    for operation in (lambda: app.prepare(invalid, True), lambda: count_request(app, invalid, RequestError)):
        try:
            operation()
        except RequestError:
            failure_checks += 1
        else:
            raise AssertionError("native/bridge accepted malformed media")
print(json.dumps({"native_cpu_differential": "passed", "gpu_generation": False, "results": results}))
print(json.dumps({"native_media_failure_checks": failure_checks, "gpu_generation": False}))
if has_grammar:
    import xgrammar as xgr
    spec, compiled = app.prepare({"model": app.served, "max_tokens": 1, **requests[-1]}, True).grammar
    acceptance = []
    for sample in ('{"answer":"ok"}', '{"answer":13}'):
        matcher = xgr.GrammarMatcher(compiled)
        accepts = True
        for token in app.tok.encode(sample, add_special_tokens=False).ids:
            if not matcher.accept_token(token):
                accepts = False
                break
        acceptance.append(accepts)
    assert acceptance == [True, False], "compiled grammar did not distinguish valid and invalid schema values"
    print(json.dumps({"native_grammar_acceptance": acceptance, "xgrammar": "0.2.8", "gpu_generation": False}))
