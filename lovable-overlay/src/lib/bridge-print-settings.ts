export interface PaperPrintSettings {
  color: "bw" | "color" | "mixed";
  size: "A4" | "A3" | "A5" | "Legal";
  sides: "single" | "double" | "mixed";
  pageMode: "all" | "custom";
  range: string;
  colorRange: string;
  duplexRange: string;
  copies: number;
}

const forms = { A4: [210000, 297000], A3: [297000, 420000], A5: [148000, 210000], Legal: [215900, 355600] };

export function toBridgeOptions(settings: PaperPrintSettings, pages: number, expectedSelectedPages: number) {
  if (!Number.isSafeInteger(pages) || pages < 1 || pages > 500) throw new Error("Bridge supports documents from 1 to 500 pages.");
  if (!Object.hasOwn(forms, settings.size) || !["all", "custom"].includes(settings.pageMode) ||
      !["bw", "color", "mixed"].includes(settings.color) || !["single", "double", "mixed"].includes(settings.sides) ||
      !Number.isSafeInteger(settings.copies) || settings.copies < 1 || settings.copies > 99) {
    throw new Error("The stored PaperPrint settings are invalid.");
  }
  const range = settings.pageMode === "all" ? "" : normalized(settings.range, pages);
  if ((range === "" ? pages : range.split(",").length) !== expectedSelectedPages) {
    throw new Error("PAGE_COUNT_MISMATCH: the selected pages differ from the approved order.");
  }
  const [widthUm, heightUm] = forms[settings.size];
  return {
    mode: {
      widthUm, heightUm, orientation: "portrait", ink: settings.color === "color" ? "colour" : "mono",
      binding: settings.sides === "double" ? "longEdge" : "simplex", scale: "fit",
    },
    copies: settings.copies, range,
    colourRanges: settings.color === "mixed" ? normalized(settings.colorRange, pages) : "",
    duplexRanges: settings.sides === "mixed" ? normalized(settings.duplexRange, pages) : "",
  };
}

function normalized(input: string, pages: number) {
  const selected = new Set<number>();
  for (const token of input.split(",")) {
    const part = token.trim();
    if (!part) continue;
    const match = /^(\d+)\s*(?:-\s*(\d+))?$/.exec(part);
    if (!match) throw new Error("Invalid approved page range.");
    const from = Number(match[1]);
    const to = Number(match[2] ?? match[1]);
    if (from < 1 || from > to || to > pages) throw new Error("Invalid approved page range.");
    for (let page = from; page <= to; page++) selected.add(page);
  }
  if (selected.size === 0) throw new Error("The approved page range is empty.");
  return [...selected].sort((a, b) => a - b).join(",");
}
