"""Run in an installed TensorFold 0.6.1 CPU environment with the owned launcher.

Only an isolated tiny tokenizer/template fixture is created. No model weights,
GPU initialization, prefill or generation are used. Unlike native_cpu_probe.py,
this metadata probe does not require a downloaded real-model cache.
"""
from copy import deepcopy
import hashlib
import importlib.util
import inspect
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace

import tensorfold
from tensorfold.cuda.server import App
from tensorfold.server.errors import RequestError
from tokenizers import Tokenizer, models, pre_tokenizers


launcher_path = Path(sys.argv[1])
spec = importlib.util.spec_from_file_location("harness_bridge_probe", launcher_path)
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)
assert tensorfold.__version__ == bridge.TENSORFOLD_VERSION


def forbid_generation(*args, constraint=None, **kwargs):
    raise AssertionError("metadata probe attempted generation")


source = (
    "{% if reasoning_effort is defined and reasoning_effort not in ['low', 'medium', 'xhigh'] %}"
    "{{ raise_exception('unsupported effort') }}{% endif %}"
    "{% for message in messages %}{{ message.role }}:{{ message.content }}\n{% endfor %}"
    "assistant:{% if enable_thinking %}<think>{{ reasoning_effort | default('medium') }}{% endif %}"
)
with TemporaryDirectory() as temporary:
    directory = Path(temporary)
    tokenizer = Tokenizer(models.WordLevel({"<unk>": 0, "user": 1, "assistant": 2, "hello": 3},
                                          unk_token="<unk>"))
    tokenizer.pre_tokenizer = pre_tokenizers.Whitespace()
    tokenizer.save(str(directory / "tokenizer.json"))
    (directory / "tokenizer_config.json").write_text(json.dumps({"chat_template": "unused file fallback"}))
    (directory / "chat_template.jinja").write_text(source)
    (directory / "config.json").write_text(json.dumps({"max_position_embeddings": 256}))
    app = App(SimpleNamespace(eos=[], generate=forbid_generation), directory, "fixture-model",
              default_thinking=True, context_window=128, reasoning_effort="low", thinking_budget=0)
    capabilities, fingerprint, provenance = bridge.capability_metadata(app)
    assert capabilities["reasoning_efforts"] == ["low", "medium", "xhigh"]
    assert capabilities["default_reasoning_effort"] == "low"
    assert "thinking_control" not in capabilities
    assert "default_thinking" not in capabilities
    assert capabilities["vision"] is False and capabilities["video"] is False
    assert fingerprint == hashlib.sha256(source.encode("utf-8")).hexdigest()
    assert provenance["template_identity"] == "equivalent_active_compilation"
    for field in ("reasoning_replay_field", "preserve_reasoning", "reasoning_with_tools"):
        assert field not in capabilities

    results = []
    for effort in ("none", "low", "medium", "high", "xhigh"):
        request = {"model": app.served, "messages": [{"role": "user", "content": "hello"}],
                   "reasoning_effort": effort, "max_tokens": 1}
        prepared = app.prepare(deepcopy(request), True)
        counted = bridge.count_request(app, {**deepcopy(request), "return_tokens": True}, RequestError,
                                       capabilities, chat_template_sha256=fingerprint, provenance=provenance)
        assert counted["tokens"] == prepared.prompt
        assert counted["chat_template_sha256"] == fingerprint
        assert prepared.thinking is (effort != "none")
        results.append({"effort": effort, "count": counted["count"], "thinking": prepared.thinking})
    (directory / "chat_template.jinja").write_text("changed {{ messages }}")
    assert bridge.capability_metadata(app)[1] is None
    assert bridge.capability_metadata(app)[2]["tokenizer_sha256"] == provenance["tokenizer_sha256"]

    # Run actual pinned native preparation on synthetic counterexample shapes.
    # The native server forwards enable_thinking for all of them; that forwarding
    # alone establishes neither an off switch nor the consumed keyword.
    counterexamples = []
    for shape, candidate in (
        ("empty-efforts", "{% for message in messages %}{{ message.content }}{% endfor %}assistant:"),
        ("gpt-oss-always-thinking-shape", (
            "{% if reasoning_effort is defined and reasoning_effort not in ['low', 'medium', 'high'] %}"
            "{{ raise_exception('unsupported effort') }}{% endif %}assistant:<think>")),
        ("deepseek-thinking-keyword-shape", "assistant:{% if thinking | default(true) %}<think>{% endif %}"),
    ):
        (directory / "chat_template.jinja").write_text(candidate)
        candidate_app = App(SimpleNamespace(eos=[], generate=forbid_generation), directory, "fixture-model",
                            default_thinking=True, context_window=128, thinking_budget=0)
        candidate_caps, candidate_hash, _ = bridge.capability_metadata(candidate_app)
        assert "thinking_control" not in candidate_caps
        assert "default_thinking" not in candidate_caps
        assert candidate_hash == hashlib.sha256(candidate.encode("utf-8")).hexdigest()
        prompts = []
        for enabled in (False, True):
            request = {"model": candidate_app.served, "messages": [{"role": "user", "content": "hello"}],
                       "chat_template_kwargs": {"enable_thinking": enabled}, "max_tokens": 1}
            prepared = candidate_app.prepare(deepcopy(request), True)
            counted = bridge.count_request(candidate_app, {**deepcopy(request), "return_tokens": True},
                                           RequestError, candidate_caps, chat_template_sha256=candidate_hash)
            assert counted["tokens"] == prepared.prompt
            assert "thinking_control" not in counted["capabilities"]
            prompts.append(prepared.prompt)
        assert prompts[0] == prompts[1], "counterexample unexpectedly consumed enable_thinking"
        counterexamples.append({"shape": shape, "capabilities": candidate_caps,
                                "enable_thinking_changes_prompt": False})

print(json.dumps({"native_metadata_cpu_probe": "passed", "tensorfold_version": tensorfold.__version__,
                  "native_app_source_sha256": hashlib.sha256(Path(inspect.getsourcefile(App)).read_bytes()).hexdigest(),
                  "native_template_source_sha256": hashlib.sha256(
                      Path(inspect.getsourcefile(type(app.template))).read_bytes()).hexdigest(),
                  "capabilities": capabilities, "chat_template_sha256": fingerprint,
                  "provenance": provenance, "results": results, "counterexamples": counterexamples,
                  "gpu_generation": False}))
