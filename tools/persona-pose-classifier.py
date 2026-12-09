#!/usr/bin/env python3
"""Fail-open loopback pose classifier over GoEmotions ONNX int8 logits."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
import json
import math
import os
import socket
import sys
import threading

SHARED_POSES = ("neutral", "happy", "amused", "thinking", "annoyed", "surprised")
POSE_EMOTIONS = {
    "amused": ("amusement",),
    "annoyed": ("annoyance", "anger", "disapproval", "disgust"),
    "happy": (
        "joy",
        "excitement",
        "gratitude",
        "admiration",
        "approval",
        "optimism",
        "pride",
        "love",
        "relief",
        "caring",
    ),
    "thinking": ("curiosity", "confusion", "realization"),
    "surprised": ("surprise",),
}

DEFAULT_LISTEN = "127.0.0.1:17885"
DEFAULT_MODEL_DIR = "/opt/gamecult/pose-classifier/model"
DEFAULT_MIN_CONFIDENCE = 0.35
DEFAULT_NEUTRAL_DOMINANCE = 0.70
DEFAULT_NEUTRAL_OVERRIDE_FLOOR = 0.50
MAX_BODY_BYTES = 16384
MODEL_NAME = "roberta-base-go_emotions-onnx-int8"


def _sigmoid(x: float) -> float:
    if x >= 0.0:
        return 1.0 / (1.0 + math.exp(-x))
    z = math.exp(x)
    return z / (1.0 + z)


def _label_for(id2label, idx: int):
    if isinstance(id2label, dict):
        return id2label.get(str(idx), id2label.get(idx))
    return id2label[idx] if 0 <= idx < len(id2label) else None


def select_pose(
    logits,
    id2label,
    min_confidence: float = DEFAULT_MIN_CONFIDENCE,
    neutral_dominance: float = DEFAULT_NEUTRAL_DOMINANCE,
    neutral_override_floor: float = DEFAULT_NEUTRAL_OVERRIDE_FLOOR,
):
    """Map 28 GoEmotions logits to (pose, emotion, score) using sigmoid + max aggregation."""
    probs = {}
    for idx, raw_logit in enumerate(logits):
        label = _label_for(id2label, idx)
        if label is not None:
            probs[label] = _sigmoid(float(raw_logit))

    best_pose = "neutral"
    best_emotion = "neutral"
    best_score = -1.0
    for pose, emotions in POSE_EMOTIONS.items():
        pose_emotion = max(emotions, key=lambda name: probs.get(name, 0.0))
        pose_score = probs.get(pose_emotion, 0.0)
        if pose_score > best_score:
            best_pose = pose
            best_emotion = pose_emotion
            best_score = pose_score

    neutral_score = probs.get("neutral", 0.0)
    if best_score >= min_confidence and not (
        neutral_score >= neutral_dominance and best_score < neutral_override_floor
    ):
        return (best_pose, best_emotion, best_score)
    return ("neutral", "neutral", neutral_score)


def _is_loopback(host: str) -> bool:
    if host == "localhost":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def parse_listen(listen: str):
    host, sep, port_str = listen.rpartition(":")
    if not sep:
        raise ValueError(f"POSE_CLASSIFIER_LISTEN must be host:port: {listen!r}")
    host = host.strip("[]")
    if not _is_loopback(host):
        raise ValueError(f"POSE_CLASSIFIER_LISTEN must be loopback: {listen!r}")
    return host, int(port_str)


def load_classifier(
    model_dir: str = DEFAULT_MODEL_DIR,
    min_confidence: float = DEFAULT_MIN_CONFIDENCE,
    neutral_dominance: float = DEFAULT_NEUTRAL_DOMINANCE,
    neutral_override_floor: float = DEFAULT_NEUTRAL_OVERRIDE_FLOOR,
):
    import numpy as np
    import onnxruntime as ort
    from tokenizers import Tokenizer

    with open(os.path.join(model_dir, "config.json"), "r", encoding="utf-8") as fh:
        id2label = json.load(fh)["id2label"]

    tokenizer = Tokenizer.from_file(os.path.join(model_dir, "tokenizer.json"))
    tokenizer.enable_truncation(max_length=256)

    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 2
    opts.inter_op_num_threads = 1
    session = ort.InferenceSession(
        os.path.join(model_dir, "onnx", "model_quantized.onnx"),
        sess_options=opts,
        providers=["CPUExecutionProvider"],
    )
    input_names = {inp.name for inp in session.get_inputs()}
    infer_sem = threading.Semaphore(2)

    def classify(text: str):
        if not text.strip():
            return ("neutral", "neutral", 1.0)
        encoded = tokenizer.encode(text)
        feed = {
            "input_ids": np.array([encoded.ids], dtype=np.int64),
            "attention_mask": np.array([encoded.attention_mask], dtype=np.int64),
        }
        if "token_type_ids" in input_names:
            feed["token_type_ids"] = np.zeros_like(feed["input_ids"])
        with infer_sem:
            logits = session.run(None, feed)[0][0]
        return select_pose(logits, id2label, min_confidence, neutral_dominance, neutral_override_floor)

    return classify


def make_handler(classify_fn):
    class PoseHandler(BaseHTTPRequestHandler):
        timeout = 5

        def log_message(self, format, *args):  # noqa: A002
            pass

        def _send_json(self, status: int, payload: dict):
            data = json.dumps(payload).encode("utf-8")
            try:
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
            except (BrokenPipeError, ConnectionResetError):
                self.close_connection = True

        def do_GET(self):  # noqa: N802
            if self.path == "/health":
                return self._send_json(200, {"ok": True, "model": MODEL_NAME})
            return self._send_json(404, {"error": "not found"})

        def do_POST(self):  # noqa: N802
            if self.path != "/classify":
                return self._send_json(404, {"error": "not found"})
            raw_len = self.headers.get("Content-Length")
            if raw_len is None:
                return self._send_json(400, {"error": "missing Content-Length"})
            try:
                length = int(raw_len)
            except ValueError:
                return self._send_json(400, {"error": "invalid Content-Length"})
            if length < 0:
                return self._send_json(400, {"error": "invalid Content-Length"})
            if length > MAX_BODY_BYTES:
                self.close_connection = True
                return self._send_json(413, {"error": "payload too large"})
            raw = self.rfile.read(length)
            try:
                body = json.loads(raw.decode("utf-8"))
            except (UnicodeDecodeError, json.JSONDecodeError):
                return self._send_json(400, {"error": "invalid JSON"})
            if not isinstance(body, dict) or not isinstance(body.get("text"), str):
                return self._send_json(400, {"error": "text must be a string"})
            text = body["text"]
            if not text.strip():
                pose, emotion, score = ("neutral", "neutral", 1.0)
            else:
                try:
                    pose, emotion, score = classify_fn(text)
                except Exception:
                    return self._send_json(500, {"error": "classification failed"})
            return self._send_json(200, {"pose": pose, "emotion": emotion, "score": round(float(score), 6)})

    return PoseHandler


def create_server(host: str, port: int, classify_fn):
    family = socket.AF_INET6 if ":" in host else socket.AF_INET

    class _Server(ThreadingHTTPServer):
        address_family = family

    return _Server((host, port), make_handler(classify_fn))


def main(env=None):
    env = os.environ if env is None else env
    host, port = parse_listen(env.get("POSE_CLASSIFIER_LISTEN", DEFAULT_LISTEN))
    classify_fn = load_classifier(
        model_dir=env.get("POSE_MODEL_DIR", DEFAULT_MODEL_DIR),
        min_confidence=float(env.get("POSE_MIN_CONFIDENCE", DEFAULT_MIN_CONFIDENCE)),
        neutral_dominance=float(env.get("POSE_NEUTRAL_DOMINANCE", DEFAULT_NEUTRAL_DOMINANCE)),
        neutral_override_floor=float(env.get("POSE_NEUTRAL_OVERRIDE_FLOOR", DEFAULT_NEUTRAL_OVERRIDE_FLOOR)),
    )
    server = create_server(host, port, classify_fn)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:  # pragma: no cover
        print(f"pose classifier failed: {exc}", file=sys.stderr)
        sys.exit(1)
