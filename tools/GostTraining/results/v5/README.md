# V5: исправленное обучение на пяти начертаниях ГОСТ A/B

Зафиксирован отдельный исследовательский кандидат. Веса программы
`ocr/tessdata/rus_gost.traineddata` не заменялись: в поставке остаётся V3 с SHA
`c92b7c889f0bd4fb07ca90148c011be7a1865be2b8bba036fa1a86d875a5add0`.

Выбранный по отложенной разработческой выборке кандидат:

- **float LSTM**, 15 301 764 байта, SHA-256
  `2cdf32d605eda10b273fa5e289375a951f2ee84c58d7d47655a288044fc264bc`;
- путь измеренного файла:
  `artifacts/gost-v5/prepared/runs/corrected-2500/float/rus_gost.traineddata`;
- неизменённый английский компонент: SHA-256
  `7d4322bd2a7749724879683fc3912cb542f19906c83bcc1a52132556427170b2`;
- [план выбора](selection-plan.json) был записан до оценки кандидатов;
  [окончательный выбор](selection.json) и [карточка](model-card.json) заморожены
  **до передачи модели независимым проверяющим**. Обучение после этого не продолжалось.

## Данные и исправленная разметка

2500 обучающих и 420 разработческих строк отрисованы кодом программы:
`TrainingCorpusExport` → Skia → `FieldCrop.Prepare`. Использованы Metrolog Type A
Slanted и OpenGOST Type A/B, прямые и с наклоном 15°. Это пять начертаний трёх
закреплённых OFL-шрифтов; настоящих шрифтов АСКОН/T-FLEX/Altium здесь нет.

Слова взяты из закреплённого `ru_RU.dic` LibreOffice, только как материал для
авторских синтетических строк. Словарь не подключался к распознаванию. Сохранены
[источник](word-source.json) и [полное разрешительное уведомление автора](LICENSE.word-source.txt).
Русский базовый LSTM взят из `tessdata_best`, его лицензия Apache-2.0 сохранена в логах запуска.

Разделы не пересекаются по полным строкам и семействам слов: регистр и Е/Ё
объединяются **только для разделения и исключения данных**. В изображении, GT и
оценке сохраняются исходные `ё/Ё`, регистр, кириллица и латиница. Зарезервированы
слова существующего прогона алфавита, новых визуальных проб, эталонов 49 реальных
PDF, прежней оценки V3 и независимой проверки. Последняя передала только хеши
запрещённых слов/строк; её ответы и результаты при выборе не открывались.

Исходные [тексты](corpus-truths.json), [TSV для отрисовки](corpus-lines.tsv),
[манифест](corpus-manifest.json), [хеши обучающих вырезок](train-crops.json) и
[разработческих вырезок](development-crops.json) сохранены. Все 66 русских букв
встречаются в **каждом начертании обоих разделов**, включая `ё` и `Ё`.
Первые 330 строк каждого раздела обеспечивают это в обычных словах с контекстом,
без случайных буквенных «дриллов».

Подготовка LSTMF выполнялась с `--box-geometry ink --box-padding 2`: рамка по
пикселям `<200`, с запасом два пикселя, а не по всей картинке с белыми полями.
Из русского LSTMF явно исключена 101 строка с неподдерживаемой латиницей:
**2403 обучающих + 416 разработческих LSTMF**. В оценке остаются все 420 строк,
в том числе смешанные. Все 66 букв присутствуют и в фактически подготовленных данных.

[Аудит подготовки](preparation-audit.json) проверил каждый из 2819 примеров:
рамка строго меньше всей картинки, координаты соответствуют `ink+2`, отдельные
диакритические точки учитываются, GT и исходные PNG не изменены. Полная
[запись подготовки](preparation.json) содержит входные хеши и явные исключения.
Два теста геометрии проверяют отделённые точки, координаты, края и неизменность PNG.
В `prepare.py` исправлено опасное значение по умолчанию; полный белый кадр теперь
требует явного `--allow-full-frame-ablation`.

При индексации также найдена старая ошибка имени файла в C#: формат `05d` печатал
буквальный суффикс `5d`. Он заменён на .NET `D5`. Все 5840 PNG/GT-файлов были
переименованы по проверенной взаимно однозначной связи с индексами TSV, без изменения
байтов. [Запись исправления](export-name-migration.json), [успешный экспорт](export.log).

## Фактическое обучение и выбор

Tesseract **5.5.0**, leptonica **1.84.1**, Debian 13 на CPU. Для отрисовки использован
Ubuntu 24.04 с .NET SDK 10.0.404 и зависимостями проекта. У каждого тренера OpenMP
ограничен одним потоком; подготовка использует два процесса. Исходные шрифты и их
SHA, политика, платформа и ограничения записаны в карточке.

Две заранее ограниченные стадии: 1000 итераций и продолжение с лимитом 2500.
При продолжении Tesseract обнулил счётчики, поэтому суммарно зарегистрировано
**3500 обучающих примеров, 212 обновлений**, а не «2500 эпох».
Обучение заняло **290,62 с**; подготовка, экспорт, оценки и загрузки в это число не входят.

| Форма | Точных строк из 420 | CER | Ошибок одного движка с confidence ≥0,30 |
|---|---:|---:|---:|
| V3 из поставки | 225 | 7,453% | 190 |
| 1000, float | 384 | 0,849% | 35 |
| 1000, int8 | 375 | 1,078% | 44 |
| продолжение 2500, float — выбран | **402** | **0,378%** | **17** |
| продолжение 2500, int8 | 400 | 0,355% | 20 |

Критерий: точные строки, затем CER, при полном равенстве — int8.
Поэтому выбран более крупный float-файл, хотя int8 имеет чуть меньший CER.
Это результат **одного Tesseract с неизменённым `+eng`**, а не число принятых имён
полной программы. Высокая confidence по-прежнему не гарантирует правильную строку.

Основная политика заранее совпадала с проверкой кандидата: обозначение — существующая
`designation-preserve8-psm13`, наименование — исходная вырезка и PSM 6.
Оценка использует сырое Unicode-сравнение после объединения пробелов, без подмен букв.
Дополнительный PSM 6 по всей вырезке, выполненный **после заморозки выбора**, дал
402/420 у выбранной модели против 223/420 у V3; он не влиял на выбор.
Это новый воспроизводимый опыт по исправленной методике, а не повторение прежних
неприкреплённых данных V4c «259/300».

| Начертание | V5, точных из 84 |
|---|---:|
| Metrolog A Slanted | 78 |
| OpenGOST A с наклоном | 77 |
| OpenGOST A прямой | 80 |
| OpenGOST B с наклоном | 83 |
| OpenGOST B прямой | 84 |

Все исходные ответы, оценки символов, хеши и времена чтения сохранены в
`development-*-product-policy.json`, а команды, SHA моделей, счётчики и журналы —
в `runs/corrected-1000` и `runs/corrected-2500`.

## Повторение

Из корня репозитория, с установленными зависимостями .NET/PDF/OCR и Tesseract training tools:

```bash
python3 tools/GostTraining/fetch_base.py artifacts/tessdata-best
python3 tools/GostTraining/fetch_langdata.py artifacts/gost-v5/langdata
mkdir -p artifacts/gost-v5-replay/corpus-texts
cp tools/GostTraining/results/v5/corpus-truths.json artifacts/gost-v5-replay/corpus-texts/truths.json
cp tools/GostTraining/results/v5/corpus-manifest.json artifacts/gost-v5-replay/corpus-texts/manifest.json
cp tools/GostTraining/results/v5/corpus-lines.tsv artifacts/gost-v5-replay/corpus-texts/lines.tsv
dotnet build tests/Core.Tests -c Release
DTR_TRAINING_LINES="$PWD/artifacts/gost-v5-replay/corpus-texts/lines.tsv" DTR_TRAINING_OUTPUT="$PWD/artifacts/gost-v5-replay/corpus" dotnet test tests/Core.Tests -c Release --no-build --no-restore --filter FullyQualifiedName~TrainingCorpusExport
python3 tools/GostTraining/corpus_v5.py index --corpus artifacts/gost-v5-replay/corpus-texts --rendered artifacts/gost-v5-replay/corpus
python3 tools/GostTraining/prepare.py --corpus artifacts/gost-v5-replay/corpus --output artifacts/gost-v5-replay/prepared --base-data artifacts/tessdata-best --langdata artifacts/gost-v5/langdata --evaluation-isolated --charset russian --jobs 2 --box-geometry ink --box-padding 2
python3 tools/GostTraining/train.py --prepared artifacts/gost-v5-replay/prepared --base-data artifacts/tessdata-best --run corrected-1000 --iterations 1000 --learning-rate 0.0001 --target-error-rate -1
python3 tools/GostTraining/train.py --prepared artifacts/gost-v5-replay/prepared --base-data artifacts/tessdata-best --run corrected-2500 --iterations 2500 --continue-from artifacts/gost-v5-replay/prepared/runs/corrected-1000/rus_gost_checkpoint --learning-rate 0.0001 --target-error-rate -1
python3 tools/GostTraining/evaluate.py --corpus artifacts/gost-v5-replay/corpus --split development --tessdata artifacts/gost-v5-replay/prepared/runs/corrected-2500/float --designation-preserve8-psm13 --output artifacts/gost-v5-replay/development-selected.json
```

Разбиение и исходные тексты воспроизводятся из сохранённого TSV; PNG зависят также от
Skia/OpenCV и ОС, поэтому измеренные хеши оставлены в отчётах. Для полного повторения
выбора нужно оценить обе формы обеих стадий, как в `selection-plan.json`, и запустить
`select_v5.py`. Чтобы заново создать те же тексты из словаря, предусмотрены команды
`corpus_v5.py fetch-words` и `freeze`; точные входы исключений сохранены в
[reproduction-inputs.json](reproduction-inputs.json).

## Граница доказательств

Разработческая выборка содержит 407 наименований и 13 обозначений; она намеренно
проверяет весь алфавит, а не имитирует частоты производственного потока. Шрифты
обучения и разработки совпадают. Авторские слова разделены, но про исходное
предобучение `tessdata_best` такой гарантии нет.

Нет обучения на настоящих бумажных сканах и шрифтах АСКОН, T-FLEX, Altium, KiCad,
SHX. Метрика строк не упражняет весь путь PDF, совмещение, координаты, ограничители
геометрии, правила граф и согласованную ошибку двух OCR. Проверки независимых
строк, визуальных глифов и полных реальных документов выполняются отдельно.
Ни результаты разработки, ни увеличение confidence не разрешают автоматически
включить эти веса в программу.
