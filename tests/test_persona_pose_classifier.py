import importlib.util
import json
import os
import threading
import unittest
import urllib.error
import urllib.request


def _load_classifier_module():
    path = os.path.abspath(
        os.path.join(os.path.dirname(__file__), "..", "tools", "persona-pose-classifier.py")
    )
    spec = importlib.util.spec_from_file_location("persona_pose_classifier", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


clf = _load_classifier_module()

GO_EMOTIONS_28 = [
    "admiration",
    "amusement",
    "anger",
    "annoyance",
    "approval",
    "caring",
    "confusion",
    "curiosity",
    "desire",
    "disappointment",
    "disapproval",
    "disgust",
    "embarrassment",
    "excitement",
    "fear",
    "gratitude",
    "grief",
    "joy",
    "love",
    "nervousness",
    "optimism",
    "pride",
    "realization",
    "relief",
    "remorse",
    "sadness",
    "surprise",
    "neutral",
]
ID2LABEL = {str(i): label for i, label in enumerate(GO_EMOTIONS_28)}

EXPECTED_POSE_BY_EMOTION = {
    "amusement": "amused",
    "annoyance": "annoyed",
    "anger": "annoyed",
    "disapproval": "annoyed",
    "disgust": "annoyed",
    "joy": "happy",
    "excitement": "happy",
    "gratitude": "happy",
    "admiration": "happy",
    "approval": "happy",
    "optimism": "happy",
    "pride": "happy",
    "love": "happy",
    "relief": "happy",
    "caring": "happy",
    "curiosity": "thinking",
    "confusion": "thinking",
    "realization": "thinking",
    "surprise": "surprised",
    "neutral": "neutral",
    "desire": "neutral",
    "disappointment": "neutral",
    "embarrassment": "neutral",
    "fear": "neutral",
    "grief": "neutral",
    "nervousness": "neutral",
    "remorse": "neutral",
    "sadness": "neutral",
}


class TestPoseSelection(unittest.TestCase):
    def test_all_28_goemotions_map_to_expected_shared_poses(self):
        self.assertEqual(len(GO_EMOTIONS_28), 28)
        self.assertEqual(set(EXPECTED_POSE_BY_EMOTION.keys()), set(GO_EMOTIONS_28))
        for idx, emotion in enumerate(GO_EMOTIONS_28):
            logits = [-6.0] * 28
            logits[idx] = 6.0
            pose, picked_emotion, score = clf.select_pose(logits, ID2LABEL)
            self.assertIn(pose, clf.SHARED_POSES)
            self.assertEqual(pose, EXPECTED_POSE_BY_EMOTION[emotion], f"emotion={emotion}")
            if pose == "neutral":
                self.assertEqual(picked_emotion, "neutral")
            else:
                self.assertEqual(picked_emotion, emotion)
                self.assertGreater(score, 0.99)

    def test_max_aggregation_prevents_multilabel_happy_bias(self):
        # All 10 happy labels at logit -0.4 (~0.4013 each, sum ~4.01), amusement at +1.0 (~0.7311)
        logits = [-6.0] * 28
        for idx, label in enumerate(GO_EMOTIONS_28):
            if EXPECTED_POSE_BY_EMOTION[label] == "happy":
                logits[idx] = -0.4
            elif label == "amusement":
                logits[idx] = 1.0
        pose, emotion, score = clf.select_pose(logits, ID2LABEL)
        self.assertEqual(pose, "amused")
        self.assertEqual(emotion, "amusement")
        self.assertAlmostEqual(score, 1.0 / (1.0 + 2.718281828459045 ** -1.0), places=5)

    def test_neutral_dominance_gate(self):
        neutral_idx = GO_EMOTIONS_28.index("neutral")
        joy_idx = GO_EMOTIONS_28.index("joy")

        # p_neutral >= 0.70 (logit +1.0 -> 0.731) suppresses weak non-neutral < 0.50 (logit -0.4 -> 0.401 >= 0.35)
        logits = [-6.0] * 28
        logits[neutral_idx] = 1.0
        logits[joy_idx] = -0.4
        pose, emotion, _ = clf.select_pose(logits, ID2LABEL)
        self.assertEqual((pose, emotion), ("neutral", "neutral"))

        # p_neutral >= 0.70 allows strong non-neutral >= 0.50 (logit +0.2 -> 0.5498)
        logits[joy_idx] = 0.2
        pose, emotion, score = clf.select_pose(logits, ID2LABEL)
        self.assertEqual((pose, emotion), ("happy", "joy"))
        self.assertGreaterEqual(score, 0.50)

        # p_neutral < 0.70 (logit 0.0 -> 0.50) allows non-neutral >= 0.35 (logit -0.4 -> 0.401)
        logits[neutral_idx] = 0.0
        logits[joy_idx] = -0.4
        pose, emotion, _ = clf.select_pose(logits, ID2LABEL)
        self.assertEqual((pose, emotion), ("happy", "joy"))

        # Below min_confidence 0.35 (logit -1.0 -> 0.2689) falls back to neutral even if p_neutral is low
        logits[neutral_idx] = -6.0
        logits[joy_idx] = -1.0
        pose, emotion, _ = clf.select_pose(logits, ID2LABEL)
        self.assertEqual((pose, emotion), ("neutral", "neutral"))

    def test_parse_listen_loopback_validation(self):
        self.assertEqual(clf.parse_listen("127.0.0.1:17885"), ("127.0.0.1", 17885))
        self.assertEqual(clf.parse_listen("[::1]:17885"), ("::1", 17885))
        self.assertEqual(clf.parse_listen("localhost:17885"), ("localhost", 17885))
        for bad in ("0.0.0.0:17885", "10.0.0.1:17885", "127.evil.com:17885", "127.0.0.1"):
            with self.assertRaises(ValueError):
                clf.parse_listen(bad)


class TestPoseHttpServer(unittest.TestCase):
    def setUp(self):
        self.calls = []

        def fake_classify(text):
            self.calls.append(text)
            return ("amused", "amusement", 0.875)

        self.server = clf.create_server("127.0.0.1", 0, fake_classify)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()

    def _request(self, method, path, body_bytes=None, headers=None):
        req = urllib.request.Request(
            f"http://127.0.0.1:{self.port}{path}",
            data=body_bytes,
            method=method,
            headers=headers or {},
        )
        try:
            with urllib.request.urlopen(req, timeout=3) as resp:
                return resp.status, json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as err:
            return err.code, json.loads(err.read().decode("utf-8"))

    def test_health_endpoint(self):
        status, data = self._request("GET", "/health")
        self.assertEqual(status, 200)
        self.assertEqual(data, {"ok": True, "model": "roberta-base-go_emotions-onnx-int8"})

    def test_classify_normal_and_whitespace(self):
        status, data = self._request(
            "POST",
            "/classify",
            json.dumps({"text": "haha nice one"}).encode("utf-8"),
            {"Content-Type": "application/json"},
        )
        self.assertEqual(status, 200)
        self.assertEqual(data, {"pose": "amused", "emotion": "amusement", "score": 0.875})
        self.assertEqual(self.calls, ["haha nice one"])

        status, data = self._request(
            "POST",
            "/classify",
            json.dumps({"text": "   \t\n  "}).encode("utf-8"),
            {"Content-Type": "application/json"},
        )
        self.assertEqual(status, 200)
        self.assertEqual(data, {"pose": "neutral", "emotion": "neutral", "score": 1.0})
        self.assertEqual(self.calls, ["haha nice one"], "whitespace text must not invoke classifier")

    def test_classify_rejects_oversize_and_bad_json(self):
        oversize = json.dumps({"text": "a" * 16385}).encode("utf-8")
        self.assertGreater(len(oversize), 16384)
        status, _ = self._request("POST", "/classify", oversize, {"Content-Type": "application/json"})
        self.assertEqual(status, 413)

        for bad in (b"{not-json", b"{}", json.dumps({"text": 123}).encode("utf-8"), json.dumps(["hi"]).encode("utf-8")):
            status, _ = self._request("POST", "/classify", bad, {"Content-Type": "application/json"})
            self.assertEqual(status, 400)

    def test_classify_exception_returns_500_json_and_handler_sets_timeout(self):
        self.assertEqual(clf.make_handler(lambda _: None).timeout, 5)

        def exploding_classify(_text):
            raise RuntimeError("ort exploded with secret path /opt/internal")

        srv = clf.create_server("127.0.0.1", 0, exploding_classify)
        t = threading.Thread(target=srv.serve_forever, daemon=True)
        t.start()
        try:
            req = urllib.request.Request(
                f"http://127.0.0.1:{srv.server_address[1]}/classify",
                data=json.dumps({"text": "boom"}).encode("utf-8"),
                method="POST",
                headers={"Content-Type": "application/json"},
            )
            with self.assertRaises(urllib.error.HTTPError) as ctx:
                urllib.request.urlopen(req, timeout=3)
            self.assertEqual(ctx.exception.code, 500)
            body = json.loads(ctx.exception.read().decode("utf-8"))
            self.assertEqual(body, {"error": "classification failed"})
        finally:
            srv.shutdown()
            srv.server_close()


if __name__ == "__main__":
    unittest.main()
