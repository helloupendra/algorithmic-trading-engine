"""tools/embed_texts.py with a tiny made-up model: nothing here downloads anything."""
import importlib.util
import io
import json
import math
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import _bootstrap  # noqa: F401

from tools import embed_texts

HAVE_TORCH = all(importlib.util.find_spec(m) for m in ("torch", "transformers"))
WORDS = "[PAD] [UNK] [CLS] [SEP] [MASK] the kill switch stops every run max pain open interest walls represent this sentence for searching relevant passages : ( empty )".split()


def tiny_model(folder: Path) -> None:
    import torch
    from transformers import BertConfig, BertModel, BertTokenizer
    torch.manual_seed(7)
    folder.mkdir(parents=True)
    (folder / "words.txt").write_text("\n".join(dict.fromkeys(WORDS)), encoding="utf-8")
    BertTokenizer(str(folder / "words.txt")).save_pretrained(folder)
    BertModel(BertConfig(vocab_size=len(set(WORDS)), hidden_size=16, num_hidden_layers=1, num_attention_heads=2,
                         intermediate_size=16, max_position_embeddings=512)).save_pretrained(folder)


@unittest.skipUnless(HAVE_TORCH, "torch and transformers are the optional research profile")
class EmbedderTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.folder = Path(cls.tmp.name) / "model"
        tiny_model(cls.folder)
        cls.embedder = embed_texts.Embedder(cls.folder, threads=1)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_vectors_are_unit_length_and_in_the_order_asked(self):
        texts = ["max pain open interest walls " * 5, "the kill switch", "", "open interest"] * 6     # more than one batch
        vectors, tokens = self.embedder.embed(texts, "passage")
        self.assertEqual((24, 16), (len(vectors), len(vectors[0])))
        self.assertGreater(tokens, 24)
        for v in vectors:
            self.assertAlmostEqual(1.0, math.sqrt(sum(x * x for x in v)), places=3)
        for text, v in zip(texts[:4], vectors[:4]):
            alone = self.embedder.embed([text], "passage")[0][0]
            self.assertLess(max(abs(a - b) for a, b in zip(alone, v)), 1e-3, text)

    def test_a_question_carries_the_model_s_instruction_and_a_passage_does_not(self):
        q, p = (self.embedder.embed(["kill switch"], kind)[0][0] for kind in ("query", "passage"))
        with_prefix = self.embedder.embed([embed_texts.QUERY_PREFIX + "kill switch"], "passage")[0][0]
        self.assertNotEqual(q, p)
        self.assertEqual(with_prefix, q)

    def serve(self, folder, *lines):
        out = io.StringIO()
        with mock.patch.object(sys, "stdin", io.StringIO("".join(line + "\n" for line in lines))), \
                mock.patch.object(sys, "stdout", out), mock.patch.object(embed_texts.os, "nice", lambda _: 0):
            code = embed_texts.serve(folder)
        return code, [json.loads(line) for line in out.getvalue().splitlines()]

    def test_it_says_when_it_is_ready_and_a_bad_request_does_not_end_the_next(self):
        code, (ready, bad, wrong, good) = self.serve(
            self.folder, "{nonsense", json.dumps({"kind": "answer", "texts": ["x"]}), json.dumps({"kind": "query", "texts": ["max pain"]}))
        self.assertEqual((0, True, 16), (code, ready["ready"], ready["dimensions"]))
        self.assertIn("JSONDecodeError", bad["error"])
        self.assertIn("query | passage", wrong["error"])
        self.assertEqual(16, len(good["vectors"][0]))

    def test_without_the_weights_it_says_so_and_leaves(self):
        code, lines = self.serve(Path(self.tmp.name) / "nothing")
        self.assertEqual(embed_texts.NOT_INSTALLED, code)
        self.assertIn("is not on this machine", lines[0]["error"])


class DownloadTests(unittest.TestCase):
    def test_a_file_that_is_not_the_one_expected_is_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            (Path(tmp) / "model.safetensors").write_bytes(b"something else")
            hub = mock.Mock(snapshot_download=mock.Mock(return_value=tmp))
            with mock.patch.dict(sys.modules, {"huggingface_hub": hub}), self.assertRaisesRegex(RuntimeError, "not the file expected"):
                embed_texts.download(Path(tmp))
            self.assertEqual(embed_texts.REVISION, hub.snapshot_download.call_args.kwargs["revision"])

    def test_the_api_looks_for_the_same_model_at_the_same_revision(self):
        code = (Path(__file__).resolve().parents[2] / "AlgoTrading.Api" / "Services" / "AiSearch" / "LocalEmbeddingProcess.cs").read_text(encoding="utf-8")
        self.assertIn(f'"{embed_texts.REVISION}"', code)
        self.assertIn(f'"{embed_texts.snapshot().parents[1].name}"', code)


if __name__ == "__main__":
    unittest.main()
