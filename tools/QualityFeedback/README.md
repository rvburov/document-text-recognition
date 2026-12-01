# Verified OCR feedback → offline training corpus

Requires Python 3 and Pillow. Works with an explicitly exported analysis ZIP or a
local audit directory containing `feedback.jsonl` and opted-in `crops/*.png`.
No PDF files, network service, OCR pseudo-labels or production model writes are involved.

Each confirmed field is one UTF-8 JSON line:

```json
{"schemaVersion":1,"verified":true,"sourceDocumentSha256":"64 hexadecimal characters","role":"Name","truth":"Ёмкость Modbus","singleLine":true,"crop":{"file":"crops/123/name.png","sha256":"complete original PNG SHA-256"}}
```

The user must verify the visible crop and its **complete single-line** truth.
`Designation`, `Name`, `Type` are the allowed roles. Unverified records and fields not
explicitly marked single-line are skipped. Verified missing/corrupt crops, conflicting
labels and multiline/control-character truths are errors. No labels are inferred from
OCR results, confidence, filenames or the surrounding documents. Script, case and ё/Ё
are preserved; a field may contain Cyrillic and Latin. Multiline names need separately
reviewed line crops; do not set `singleLine:true` for the whole multiline image.

## Import and check

```bash
python3 tools/QualityFeedback/import_feedback.py import --input "Для анализа.zip" --output artifacts/feedback-001
python3 tools/QualityFeedback/import_feedback.py check --corpus artifacts/feedback-001 --require-ready
```

The new directory contains 8-bit grayscale PNGs, `.gt.txt`, compatible per-split
`lines.json`, a manifest and immutable split-registry snapshot. Transparency is
composited on white. Original PNG SHA-256, all PNG chunk CRCs, full image decoding,
normalized PNG SHA and pixel identity are checked. ZIP traversal, symlinks, path
collisions and oversized payloads are rejected. File size/pixel limits are defined
in the importer; imported images must be at most 8 bits per channel.

The split is deterministic by source-document SHA (80/10/10). A document never moves
between train/development/evaluation. Identical pixels are deduplicated even if PNG
encoding differs; different verified truth for the same pixels is an error. Repeated
text in **different images/documents is allowed**: this is document/image holdout,
not unseen-vocabulary evaluation. Identical crops seen in multiple documents have
one deterministic owner; all other occurrences are omitted.

`trainingDataReady` means all three partitions contain verified crops and their hashes
check out. It does not mean the model is ready for production. Very small feedback
batches may have empty partitions; gather more distinct documents while keeping the seed.
Never choose a seed after looking at model scores.

For the next batch, preserve the registry and prior corpora:

```bash
python3 tools/QualityFeedback/import_feedback.py import --input audit-next --registry artifacts/feedback-001/registry.json --output artifacts/feedback-002
```

Existing registry files are never modified. Previously registered crops are omitted
from the new corpus. Continue to evaluate candidates on **all prior frozen holdouts**,
not just the latest batch. Keep corrected conflicting labels in a separately reviewed
new data version; the importer deliberately refuses silently relabelling old pixels.

Accumulate small batches before training:

```bash
python3 tools/QualityFeedback/import_feedback.py merge --corpus artifacts/feedback-001 --corpus artifacts/feedback-002 --output artifacts/feedback-all-002
python3 tools/QualityFeedback/import_feedback.py check --corpus artifacts/feedback-all-002 --require-ready
```

Then pass the accumulated directory to preparation/evaluation. Repeat the next import
with `--registry artifacts/feedback-all-002/registry.json`. Merging validates snapshots,
deduplicates images and copies confirmed GT/PNG bytes without moving any document.
Conflicting registries are rejected. This lets one or two corrections per audit run
gradually accumulate into usable train/development/evaluation partitions.

## Train a separate candidate

The existing Tesseract tools provide genuine CPU training. They require installed
Tesseract training binaries; fetch commands pin the public Apache-2.0 training sources.
The production `ocr/tessdata` is never an output directory.

```bash
python3 tools/GostTraining/fetch_base.py artifacts/tessdata-best
python3 tools/GostTraining/fetch_langdata.py artifacts/feedback-langdata
python3 tools/GostTraining/prepare.py --corpus artifacts/feedback-001 --output artifacts/feedback-training-001 --base-data artifacts/tessdata-best --langdata artifacts/feedback-langdata --evaluation-isolated --verified-feedback-corpus --charset russian --jobs 2 --box-geometry ink --box-padding 2
python3 tools/GostTraining/train.py --prepared artifacts/feedback-training-001 --base-data artifacts/tessdata-best --run candidate-1000 --iterations 1000 --learning-rate 0.0001 --target-error-rate -1
python3 tools/GostTraining/evaluate.py --corpus artifacts/feedback-001 --split development --tessdata artifacts/feedback-training-001/runs/candidate-1000/float --designation-preserve8-psm13 --output artifacts/feedback-training-001/development.json
```

The explicit `--verified-feedback-corpus` validates the frozen registry and document,
original-image and normalized-image partitions before allowing repeated truths.
Without this flag the previous strict synthetic text-holdout checks remain unchanged.
With `--evaluation-isolated`, preparation does not read evaluation PNGs/GT.
Unregistered files and `--supplement-train` are forbidden in verified-feedback mode;
merge verified snapshots instead.

Raw Latin labels remain unchanged. The Russian LSTM preparation explicitly excludes
unsupported characters and records those lines; unchanged `+eng` is used for **all**
development/evaluation rows. Inspect exclusions and actual prepared counts rather
than claiming every verified line trained the Russian network.

Choose iterations/form using development only; freeze model and input SHA-256 before
opening evaluation. Do not repeatedly tune on the evaluation partition.

## Continue a previous float candidate

Use an explicit immutable float checkpoint from the **same pinned Russian charset**:

```bash
sha256sum artifacts/feedback-training-001/runs/candidate-1000/rus_gost_checkpoint
python3 tools/GostTraining/train.py --prepared artifacts/feedback-training-002 --base-data artifacts/tessdata-best --run continuation-1000 --iterations 1000 --continue-from artifacts/feedback-training-001/runs/candidate-1000/rus_gost_checkpoint --continue-from-sha256 PASTE_EXPECTED_64_HEX_FROM_PRIOR_RUN_JSON --learning-rate 0.0001 --target-error-rate -1
```

The expected SHA comes from the frozen previous run's `checkpoint_sha256`, not a hash
silently accepted from a mutable input at training time. Feedback continuation fails
without that pin or on a mismatch. `train.py` records the verified source SHA, command,
input preparation SHA and counters, and rejects input changes during training. A compatible
float LSTM may also be extracted with `combine_tessdata -e previous.traineddata
start.lstm`; pin the complete previous traineddata and extracted LSTM SHA first, and
verify its charset/recoder matches the pinned base. Int8 inference weights cannot be
fine-tuned. Training on a new list may reset counters; retain the entire chain.

## Frozen holdout gate

```bash
python3 tools/GostTraining/evaluate.py --corpus artifacts/feedback-001 --split evaluation --final-evaluation --tessdata ocr/tessdata --designation-preserve8-psm13 --output artifacts/feedback-training-001/evaluation-v3.json
python3 tools/GostTraining/evaluate.py --corpus artifacts/feedback-001 --split evaluation --final-evaluation --tessdata artifacts/feedback-training-001/runs/candidate-1000/float --designation-preserve8-psm13 --output artifacts/feedback-training-001/evaluation-candidate.json
python3 tools/QualityFeedback/gate_holdout.py --baseline artifacts/feedback-training-001/evaluation-v3.json --candidate artifacts/feedback-training-001/evaluation-candidate.json --output artifacts/feedback-training-001/holdout-gate.json
```

Repeat against the previous candidate and every older frozen holdout, with new report
paths. The gate rejects changed inputs/policy, new wrong fields, fewer exact fields
or greater character error. A passed single-engine gate still sets
`productionPromotionReady:false`: full document, two-reader agreement, mixed-script,
Windows runtime and performance checks are separate requirements. No model is shipped
or activated by these tools. User-specific training cannot be demonstrated until an
actual user-verified archive is supplied; repository tests use synthetic ingestion data.
