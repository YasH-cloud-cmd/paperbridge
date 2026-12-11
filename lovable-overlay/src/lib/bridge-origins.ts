export const paperPrintIssuer = "https://paperprint.app";
export const paperPrintOrigins = [paperPrintIssuer, "https://paperprint.ink"] as const;
export type PaperPrintOrigin = typeof paperPrintOrigins[number];

export function isPaperPrintOrigin(origin: string): origin is PaperPrintOrigin {
  return paperPrintOrigins.some((allowed) => allowed === origin);
}
