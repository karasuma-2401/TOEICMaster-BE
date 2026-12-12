#!/usr/bin/env python3
import argparse
import hashlib
import json
import math
import re
import sys
import tempfile
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / 'seed-data' / 'demo-profile'
OUTPUT = ROOT / 'outputs' / 'demo-profile-seed'
RUNBOOK = ROOT / 'docs' / 'runbooks' / 'demo-profile-seed-data.md'
DATASET = 'demo-profile-dataset.json'
BUNDLE = 'demo-profile-seed'
BUILT_INS = ('office-operations', 'contracts-negotiation', 'finance-accounting',
             'travel-hospitality', 'marketing-sales', 'hr-recruitment')
CATEGORIES = {'office', 'contracts', 'finance', 'travel', 'marketing', 'hr', 'custom'}
LEVELS = {'A2', 'B1', 'B2', 'C1'}
STATUSES = {'new', 'learning', 'review', 'mastered'}
SPEAKING_PARTS = (1, 1, 2, 2, 3, 3, 3, 4, 4, 4, 5)
WRITING_PARTS = (1, 1, 1, 1, 1, 2, 2, 3)

SHELL_RUNNER = '''#!/usr/bin/env bash
set -euo pipefail
if [[ $# -ne 1 ]]; then
    echo 'Usage: bash run-seed.sh /path/to/TOEICMaster-BE' >&2
    exit 2
fi
if [[ -z ${TOEICMASTER_SEED_ENV_FILE:-} || ! -f $TOEICMASTER_SEED_ENV_FILE ]]; then
    echo 'Set TOEICMASTER_SEED_ENV_FILE to your intended database configuration file.' >&2
    exit 2
fi
export TOEICMASTER_SEED_ENV_FILE="$(cd -- "$(dirname -- "$TOEICMASTER_SEED_ENV_FILE")" && pwd)/$(basename -- "$TOEICMASTER_SEED_ENV_FILE")"
bundle_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd -- "$1"
exec dotnet run --project src/TOEICMaster.Api -c Release --no-launch-profile -- \\
    --seed-demo-profile "--DemoProfileSeed:DatasetPath=$bundle_dir/demo-profile-dataset.json"
'''

POWERSHELL_RUNNER = '''param([Parameter(Mandatory = $true)][string]$RepositoryRoot)
$ErrorActionPreference = 'Stop'
if (-not $env:TOEICMASTER_SEED_ENV_FILE -or -not (Test-Path -LiteralPath $env:TOEICMASTER_SEED_ENV_FILE -PathType Leaf)) {
    throw 'Set TOEICMASTER_SEED_ENV_FILE to your intended database configuration file.'
}
$originalSeedEnv = $env:TOEICMASTER_SEED_ENV_FILE
$env:TOEICMASTER_SEED_ENV_FILE = (Resolve-Path -LiteralPath $originalSeedEnv).Path
$dataset = Join-Path $PSScriptRoot 'demo-profile-dataset.json'
Push-Location -LiteralPath $RepositoryRoot
try {
    dotnet run --project src/TOEICMaster.Api -c Release --no-launch-profile -- `
        --seed-demo-profile "--DemoProfileSeed:DatasetPath=$dataset"
    $seedExitCode = $LASTEXITCODE
} finally {
    Pop-Location
    $env:TOEICMASTER_SEED_ENV_FILE = $originalSeedEnv
}
exit $seedExitCode
'''


def require(condition, location, expectation):
    if not condition:
        raise ValueError(f'{location}: {expectation}')


def rows(value, location, minimum=1, maximum=None):
    require(isinstance(value, list) and len(value) >= minimum and (maximum is None or len(value) <= maximum),
            location, 'invalid number of entries')
    for index, item in enumerate(value):
        path = f'{location}[{index}]'
        require(isinstance(item, dict), path, 'expected an object')
        yield item, path


def text(value, maximum=None):
    return isinstance(value, str) and bool(value.strip()) and (maximum is None or len(value) <= maximum)


def int_in(value, minimum, maximum):
    return type(value) is int and minimum <= value <= maximum


def number_in(value, minimum, maximum):
    return type(value) in (int, float) and minimum <= value <= maximum


def texts(value):
    return isinstance(value, list) and bool(value) and all(text(item) for item in value)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f'duplicate JSON property: {key}')
        result[key] = value
    return result


def shape(item, location, fields):
    require(item.keys() == set(fields.split()), location, 'missing or unexpected properties')


def validate_attempts(dataset, name, minimum, parts=()):
    keys = set()
    last_day = 31
    for attempt, path in rows(dataset.get(name), name, minimum):
        key, day = attempt.get('key'), attempt.get('daysAgo')
        require(text(key, 100) and key.strip() == key and key not in keys, path, 'expected a unique attempt key')
        keys.add(key)
        require(int_in(day, 1, 30) and day < last_day, path, 'expected descending offsets from 1 to 30 days')
        last_day = day
        require(int_in(attempt.get('durationMinutes'), 1, 120), path, 'invalid duration')
        if not parts:
            shape(attempt, path, 'key daysAgo durationMinutes listeningRawCorrect readingRawCorrect')
            require(all(int_in(attempt.get(field), 0, 100) for field in ('listeningRawCorrect', 'readingRawCorrect')),
                    path, 'raw L&R scores must be between 0 and 100')
            continue

        score = attempt.get('estimatedScore')
        require(int_in(score, 0, 200) and score % 10 == 0, path, 'estimated score must be 0 to 200 in steps of 10')
        require(text(attempt.get('summary'), 2000) and texts(attempt.get('strengths')) and texts(attempt.get('improvements')),
                path, 'expected summary, strengths, and improvements')
        speaking = name == 'speakingAttempts'
        field = 'items' if speaking else 'questions'
        shape(attempt, path, f'key daysAgo durationMinutes estimatedScore summary strengths improvements {field}')
        for index, (item, item_path) in enumerate(rows(attempt.get(field), f'{path}.{field}', len(parts), len(parts))):
            part = parts[index]
            require(int_in(item.get('position'), index + 1, index + 1) and int_in(item.get('part'), part, part),
                    item_path, 'unexpected question number or part')
            require(text(item.get('feedback'), 1500), item_path, 'expected feedback')
            if speaking:
                validate_speaking(item, part, item_path)
            else:
                shape(item, item_path, 'position part answer criterionScore feedback suggestedRevision')
                answer = item.get('answer')
                require(text(answer) and len(answer.encode('utf-16-le', errors='surrogatepass')) <= 2 * 12_000,
                        item_path, 'Writing answers must be nonblank and at most 12,000 characters')
                require(text(item.get('suggestedRevision'), 1500) and
                        int_in(item.get('criterionScore'), 0, part + 2), item_path, 'invalid Writing response or criterion score')


def validate_speaking(item, part, location):
    shape(item, location, 'position part transcript audioSeconds accuracyScore fluencyScore pronunciationScore '
          'completenessScore prosodyScore grammarScore vocabularyScore relevanceScore rawScore feedback suggestedResponse wordIssues')
    duration = item.get('audioSeconds')
    require(text(item.get('transcript'), 5000) and text(item.get('suggestedResponse'), 1500) and
            type(duration) in (int, float) and 0 < duration < math.inf and
            int_in(item.get('rawScore'), 0, 5 if part == 5 else 3), location, 'invalid Speaking response or raw score')
    require(all(number_in(item.get(field), 0, 100) for field in
                ('accuracyScore', 'fluencyScore', 'pronunciationScore', 'completenessScore', 'prosodyScore')) and
            all(int_in(item.get(field), 0, 100) for field in ('grammarScore', 'vocabularyScore', 'relevanceScore')),
            location, 'Speaking criterion scores must be between 0 and 100')
    for issue, path in rows(item.get('wordIssues'), f'{location}.wordIssues', 0):
        shape(issue, path, 'word accuracyScore')
        require(text(issue.get('word')) and number_in(issue.get('accuracyScore'), 0, 100), path, 'invalid word issue')


def validate_flashcards(dataset):
    decks = dict.fromkeys(BUILT_INS, 8)
    for deck, path in rows(dataset.get('customFlashcardDecks'), 'customFlashcardDecks'):
        shape(deck, path, 'slug title description category targetScore estimatedMinutes cards')
        slug = deck.get('slug')
        require(text(slug, 100) and re.fullmatch(r'[a-z0-9]+(?:-[a-z0-9]+)*', slug) and slug not in decks,
                path, 'expected a unique lower-case slug')
        category = deck.get('category')
        require(all(text(deck.get(field), limit) for field, limit in (('title', 120), ('description', 400), ('targetScore', 32))) and
                text(category) and category.lower() in CATEGORIES and int_in(deck.get('estimatedMinutes'), 1, 2**31 - 1),
                path, 'invalid deck metadata')
        for ordinal, (card, card_path) in enumerate(rows(deck.get('cards'), f'{path}.cards', 1, 200), 1):
            shape(card, card_path, 'ordinal term phonetic partOfSpeech meaningVi exampleEn exampleVi collocations toeicPart level')
            level = card.get('level')
            collocations = card.get('collocations')
            require(int_in(card.get('ordinal'), ordinal, ordinal) and text(level) and level.upper() in LEVELS and
                    texts(collocations) and len('|'.join(collocations)) <= 500 and
                    all(text(card.get(field), limit) for field, limit in (('term', 120), ('phonetic', 120),
                        ('partOfSpeech', 40), ('meaningVi', 300), ('exampleEn', 400), ('exampleVi', 400), ('toeicPart', 64))),
                    card_path, 'invalid card metadata')
        decks[slug] = len(deck['cards'])

    progress = set()
    for item, path in rows(dataset.get('flashcardProgress'), 'flashcardProgress'):
        shape(item, path, 'deckSlug cardOrdinal status starred reviewCount daysAgo')
        slug, ordinal, status, count = (item.get(key) for key in ('deckSlug', 'cardOrdinal', 'status', 'reviewCount'))
        require(text(slug) and slug in decks and int_in(ordinal, 1, decks[slug]) and (slug, ordinal) not in progress and
                text(status) and status.lower() in STATUSES and type(item.get('starred')) is bool and
                int_in(count, 0 if status.lower() == 'new' else 1, 10000) and int_in(item.get('daysAgo'), 1, 30),
                path, 'invalid or duplicate progress entry')
        progress.add((slug, ordinal))

    matches = set()
    for item, path in rows(dataset.get('flashcardMatchRecords'), 'flashcardMatchRecords'):
        shape(item, path, 'deckSlug bestTimeMs bestCombo playCount daysAgo')
        slug = item.get('deckSlug')
        require(text(slug) and slug in decks and slug not in matches and
                int_in(item.get('bestTimeMs'), 1, 2**31 - 1) and int_in(item.get('bestCombo'), 1, 2**31 - 1) and
                int_in(item.get('playCount'), 1, 10000) and int_in(item.get('daysAgo'), 1, 30),
                path, 'invalid or duplicate match record')
        matches.add(slug)


def validate(data):
    require(isinstance(data, dict) and data.get('schemaVersion') == '1', 'schemaVersion', 'expected version 1')
    shape(data, 'dataset', 'schemaVersion learner lrAttempts speakingAttempts writingAttempts '
          'customFlashcardDecks flashcardProgress flashcardMatchRecords')
    learner = data.get('learner')
    require(isinstance(learner, dict), 'learner', 'expected an object')
    shape(learner, 'learner', 'defaultEmail displayName targetScore')
    email, score = learner.get('defaultEmail'), learner.get('targetScore')
    require(text(email, 254) and re.fullmatch(r'[^\s@<>]+@[^\s@<>]+', email) and text(learner.get('displayName'), 100) and
            int_in(score, 10, 990) and score % 5 == 0, 'learner', 'invalid learner metadata')
    validate_attempts(data, 'lrAttempts', 6)
    validate_attempts(data, 'speakingAttempts', 5, SPEAKING_PARTS)
    validate_attempts(data, 'writingAttempts', 5, WRITING_PARTS)
    validate_flashcards(data)


def package(dataset_bytes):
    artifacts = {
        DATASET: dataset_bytes,
        'README.md': (SOURCE / 'README.md').read_bytes(),
        'demo-profile-seed-data.md': RUNBOOK.read_bytes(),
        'run-seed.sh': SHELL_RUNNER.encode(),
        'run-seed.ps1': POWERSHELL_RUNNER.encode(),
    }
    manifest = {'schemaVersion': '1', 'feature': 'CNPMCS-83', 'entrypoint': '--seed-demo-profile', 'files': {
        name: {'sha256': hashlib.sha256(content).hexdigest(), 'sizeBytes': len(content)}
        for name, content in sorted(artifacts.items())
    }}
    artifacts['manifest.json'] = (json.dumps(manifest, indent=2) + '\n').encode()

    OUTPUT.mkdir(parents=True, exist_ok=True)
    folder = OUTPUT / BUNDLE
    folder.mkdir(exist_ok=True)
    require(not folder.is_symlink() and all(item.name in artifacts and item.is_file() and not item.is_symlink()
                for item in folder.iterdir()), str(folder), 'refusing to mix generated files with unexpected entries')
    archive = OUTPUT / f'{BUNDLE}.zip'
    with tempfile.TemporaryDirectory(dir=OUTPUT) as temporary:
        temporary_archive = Path(temporary) / archive.name
        with ZipFile(temporary_archive, 'w', compression=ZIP_DEFLATED) as bundle:
            for name, content in sorted(artifacts.items()):
                mode = 0o755 if name.endswith('.sh') else 0o644
                entry = ZipInfo(f'{BUNDLE}/{name}')
                entry.create_system = 3
                entry.external_attr = (0o100000 | mode) << 16
                bundle.writestr(entry, content, compress_type=ZIP_DEFLATED)
                destination = Path(temporary) / name
                destination.write_bytes(content)
                destination.chmod(mode)
                destination.replace(folder / name)
        temporary_archive.replace(archive)
    print(f'Bundle: {folder}\nArchive: {archive}')


def main():
    parser = argparse.ArgumentParser(description='Validate or package the secret-free demo profile dataset offline.')
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--check', action='store_true')
    mode.add_argument('--package', action='store_true')
    args = parser.parse_args()
    try:
        payload = (SOURCE / DATASET).read_bytes()
        validate(json.loads(payload, object_pairs_hook=unique_object))
        print('Demo profile dataset is valid.')
        if args.package:
            package(payload)
    except (OSError, ValueError) as error:
        print(f'Demo profile bundle: {error}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
