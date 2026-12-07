"""Seed the Collins adaptation through the TOEICMaster admin Exercise Bank API."""
import argparse
import json
import os
import re
from pathlib import Path
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

ROOT = Path(__file__).resolve().parent
PREFIX = "COLLINS-R-ADAPT-01"
MEDIA_PREFIX = "exam-media/seed/toeic-lr/reading/collins-adapt-01/"


class RejectRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


HTTP = build_opener(RejectRedirects())


def validate(dataset):
    payload = json.loads(dataset.read_text(encoding="utf-8"))
    blocks = payload["blocks"]
    if payload["datasetCode"] != PREFIX or len(blocks) != 49:
        raise ValueError("Expected the Collins Reading adaptation and its 49 blocks.")
    counts = {5: [1] * 30, 6: [4] * 4, 7: [2] * 4 + [3] * 3 + [4] * 3 + [5] * 5}
    questions = [q for block in blocks for q in block["questions"]]
    if [q["number"] for q in questions] != list(range(101, 201)):
        raise ValueError("Questions must run from 101 through 200 in order.")
    if any([len(b["questions"]) for b in blocks if b["part"] == part] != sizes for part, sizes in counts.items()):
        raise ValueError("Invalid block sizes for Parts 5–7.")
    image_keys = set()
    for block in blocks:
        for question in block["questions"]:
            if (len(question["options"]) != 4 or len(set(question["options"])) != 4
                    or question["correctKey"] not in {"A", "B", "C", "D"}
                    or any(not question[field].strip() for field in ("stem", "translation", "explanation"))):
                raise ValueError(f"Incomplete question: {question['number']}.")
        filename = block.get("imageFile")
        key = block.get("imageObjectKey")
        if block["part"] == 7:
            if not filename or not re.fullmatch(r"collins-pdf\d{3}-q\d{3}\.png", filename) or key != MEDIA_PREFIX + filename:
                raise ValueError(f"Missing or incorrect R2 key for block {block['firstQuestionNumber']}.")
            image_keys.add(key)
        elif filename or key:
            raise ValueError("Only Part 7 blocks have source passage images in this dataset.")
    if len(image_keys) != 13:
        raise ValueError("Expected 13 distinct R2 passage images.")
    return blocks, image_keys


def call(api, token, path, method="GET", body=None, content_type="application/json"):
    headers = {"Accept": "application/json", "Authorization": f"Bearer {token}"}
    if body is not None:
        headers["Content-Type"] = content_type
    request = Request(api + path, data=body, headers=headers, method=method)
    with HTTP.open(request, timeout=60) as response:
        return json.load(response)


def existing_codes(api, token):
    codes = set()
    for part in (5, 6, 7):
        page = 1
        while True:
            data = call(api, token, f"/parts/{part}/items?pageNumber={page}&pageSize=50")
            codes.update(item["code"].upper() for item in data["items"])
            if page >= data["totalPages"]:
                break
            page += 1
    return codes


def apply(base, token, blocks, draft):
    parts = urlsplit(base)
    if (not parts.hostname or parts.username or parts.query or parts.fragment or
        (parts.scheme != "https" and (parts.scheme != "http" or parts.hostname not in {"127.0.0.1", "::1", "localhost"}))):
        raise ValueError("Provide an HTTPS backend URL, or HTTP on localhost.")
    api = base.rstrip("/") + "/api/v1/admin/lr-exercise-bank"
    existing = existing_codes(api, token)
    created = skipped = 0
    for block in blocks:
        part = block["part"]
        code = f"{PREFIX}-P{part}-{block['firstQuestionNumber']}"
        if code.upper() in existing:
            skipped += 1
            continue
        questions = []
        for q in block["questions"]:
            questions.append({"code": f"{PREFIX}-Q{q['number']}", "prompt": q["stem"],
                              **dict(zip(("optionA", "optionB", "optionC", "optionD"), q["options"])),
                              "correctKey": q["correctKey"], "translation": q["translation"],
                              "explanation": q["explanation"]})
        item = {"code": code, "topic": block["topic"], "difficulty": "Medium", "status": "Draft" if draft else "Published",
                "context": "\n\n".join(block["contexts"]) or None, "audioUrl": None, "imageUrl": block.get("imageObjectKey"), "questions": questions}
        result = call(api, token, f"/parts/{part}/items", "POST", json.dumps(item, ensure_ascii=False).encode("utf-8"),
                      "application/json; charset=utf-8")
        if result["code"] != code:
            raise ValueError(f"Unexpected response for {code}.")
        existing.add(code.upper())
        created += 1
    print(f"Created {created}; already present {skipped}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=ROOT / "collins-reading-practice.json",
                        help="Path to the JSON from the Drive seed bundle.")
    parser.add_argument("--apply", action="store_true", help="Create Practice items using pre-uploaded R2 images.")
    parser.add_argument("--api-base", help="Backend origin, without /api.")
    parser.add_argument("--draft", action="store_true", help="Create Draft instead of Published items.")
    args = parser.parse_args()
    blocks, image_keys = validate(args.dataset)
    print(f"Validated {len(blocks)} items, {sum(len(b['questions']) for b in blocks)} questions, {len(image_keys)} distinct R2 image keys.")
    if args.apply:
        token = os.environ.get("TOEICMASTER_ADMIN_TOKEN")
        if not args.api_base or not token:
            parser.error("--api-base and the TOEICMASTER_ADMIN_TOKEN environment variable are required with --apply.")
        apply(args.api_base, token, blocks, args.draft)


if __name__ == "__main__":
    main()
