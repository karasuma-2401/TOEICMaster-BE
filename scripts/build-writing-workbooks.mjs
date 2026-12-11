import fs from "node:fs/promises";
import path from "node:path";
import { createRequire } from "node:module";
import { pathToFileURL } from "node:url";

// Use the bundled artifact runtime, without installing dependencies in this repo.
const runtimeModules = process.env.ARTIFACT_TOOL_NODE_MODULES;
const require = createRequire(import.meta.url);
const modulePath = require.resolve("@oai/artifact-tool", runtimeModules ? { paths: [runtimeModules] } : undefined);
const { SpreadsheetFile, Workbook } = await import(pathToFileURL(modulePath).href);
const directory = path.resolve(process.argv[2] ?? "outputs/writing-seed");
const tests = JSON.parse(await fs.readFile(path.join(directory, "resolved-tests.json"), "utf8"));
const testHeaders = [
  ["TestCode", "Title", "Description"],
  ["SequenceNumber", "ImageAssetId", "ImageAlt", "KeywordOne", "KeywordTwo", "RubricNotes", "ModelAnswer"],
  ["SequenceNumber", "Sender", "Recipient", "Subject", "EmailBody", "Directions", "RubricNotes", "ModelAnswer"],
  ["SequenceNumber", "Prompt", "MinimumWordCount", "Outline", "RubricNotes", "ModelAnswer"],
];
const bankHeaders = [
  ["Code", "Topic", "Difficulty", "Status", ...testHeaders[1].slice(1)],
  ["Code", "Topic", "Difficulty", "Status", ...testHeaders[2].slice(1)],
  ["Code", "Topic", "Difficulty", "Status", ...testHeaders[3].slice(1)],
];
const lowerFirst = (s) => s[0].toLowerCase() + s.slice(1);
const workbooks = [];
function addSheet(workbook, name, headers, rows) {
  const sheet = workbook.worksheets.add(name);
  sheet.showGridLines = false;
  const range = sheet.getRangeByIndexes(0, 0, rows.length + 1, headers.length);
  range.values = [headers, ...rows];
  range.format = { font: { name: "Arial", size: 10, color: "#172B4D" }, verticalAlignment: "top", wrapText: true };
  range.format.columnWidth = 27;
  const header = sheet.getRangeByIndexes(0, 0, 1, headers.length);
  header.format = { fill: "#17365D", font: { name: "Arial", size: 10, bold: true, color: "#FFFFFF" }, horizontalAlignment: "center", verticalAlignment: "center", wrapText: true };
  header.format.rowHeight = 30;
  for (let c = 0; c < headers.length; c++) {
    const field = headers[c];
    const column = sheet.getRangeByIndexes(0, c, rows.length + 1, 1);
    column.format.columnWidth = field === "ModelAnswer" ? 110 : ["RubricNotes", "Prompt", "EmailBody", "Directions", "Outline", "Description", "ImageAlt"].includes(field) ? 70 : field === "SequenceNumber" ? 16 : field === "ImageAssetId" ? 40 : 30;
  }
  for (let r = 0; r < rows.length; r++) {
    let lines = 1;
    for (let c = 0; c < headers.length; c++) {
      const charsPerLine = headers[c] === "ModelAnswer" ? 130 : ["RubricNotes", "Prompt", "EmailBody", "Directions", "Outline", "Description", "ImageAlt"].includes(headers[c]) ? 85 : 32;
      const cellLines = String(rows[r][c] ?? "").split("\n").reduce((sum, line) => sum + Math.max(1, Math.ceil(line.length / charsPerLine)), 0);
      lines = Math.max(lines, cellLines);
    }
    sheet.getRangeByIndexes(r + 1, 0, 1, headers.length).format.rowHeight = Math.max(38, lines * 15 + 12);
    if (r % 2 === 1) sheet.getRangeByIndexes(r + 1, 0, 1, headers.length).format.fill = "#EFF5FA";
  }
  sheet.freezePanes.freezeRows(1);
  return sheet;
}
for (const test of tests) {
  const workbook = Workbook.create();
  addSheet(workbook, "Manifest", testHeaders[0], [[test.code, test.title, test.description]]);
  for (let part = 1; part <= 3; part++) {
    const items = test.questions.filter(q => q.part === part);
    const rows = items.map(q => testHeaders[part].map(h => h === "SequenceNumber" ? q.sequenceNumber + (part === 2 ? 5 : part === 3 ? 7 : 0) : q.content[lowerFirst(h)] ?? ""));
    addSheet(workbook, `Part${part}`, testHeaders[part], rows);
  }
  workbooks.push([test.code, workbook]);
}
for (let part = 1; part <= 3; part++) {
  const workbook = Workbook.create();
  const items = tests.flatMap(t => t.questions).filter(q => q.part === part).map(q => q.content);
  addSheet(workbook, `Part${part}`, bankHeaders[part - 1], items.map(q => bankHeaders[part - 1].map(h => q[lowerFirst(h)] ?? "")));
  workbooks.push([`WRT-C81-PRACTICE-PART-${part}`, workbook]);
}
await fs.mkdir(path.join(directory, "previews"), { recursive: true });
for (const [name, workbook] of workbooks) {
  workbook.recalculate();
  const errors = await workbook.inspect({ kind: "match", searchTerm: "#REF!|#DIV/0!|#VALUE!|#NAME\\?|#NUM!", options: { useRegex: true, maxResults: 10 }, maxChars: 500 });
  console.log(name, errors.ndjson);
  for (const sheet of workbook.worksheets.items) {
    const last = String.fromCharCode(64 + sheet.getUsedRange().values[0].length);
    const preview = await workbook.render({ sheetName: sheet.name, range: `A1:${last}${Math.min(3, sheet.getUsedRange().values.length)}`, scale: 1, format: "png" });
    await fs.writeFile(path.join(directory, "previews", `${name}-${sheet.name}.png`), new Uint8Array(await preview.arrayBuffer()));
  }
  const output = await SpreadsheetFile.exportXlsx(workbook);
  await output.save(path.join(directory, `${name}.xlsx`));
}
console.log("Exported 3 complete test workbooks and 3 Part-specific Practice Bank workbooks.");
