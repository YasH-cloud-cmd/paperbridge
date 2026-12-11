export type FileAttempt = { attemptId: string; itemIndex: number };
type Status = { state: string };

/**
 * Advance a server-authorized order sequentially. Lookup must distinguish a
 * verified missing attempt from a failed lookup. Submission errors propagate.
 * A caller can safely run this again against the same ordered manifest.
 */
export async function advanceBridgeOrder(
  attempts: readonly FileAttempt[],
  io: {
    lookup(attemptId: string): Promise<Status | null>;
    submit(attempt: FileAttempt): Promise<Status>;
  },
) {
  if (!attempts.length || attempts.some((attempt, index) => attempt.itemIndex !== index) ||
      new Set(attempts.map((attempt) => attempt.attemptId)).size !== attempts.length) {
    throw new Error("The authorized file manifest is missing entries or is out of order.");
  }
  let physicalComplete = true;
  for (const attempt of attempts) {
    const prior = await io.lookup(attempt.attemptId);
    const result = prior ?? await io.submit(attempt);
    if (!["SentToWindows", "Confirmed"].includes(result.state)) {
      return { complete: false, attemptId: attempt.attemptId, state: result.state };
    }
    if (result.state !== "Confirmed") physicalComplete = false;
  }
  return { complete: true, physicalComplete };
}
