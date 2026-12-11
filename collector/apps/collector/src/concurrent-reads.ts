// Starts independent, side-effect-free reads together. The caller still awaits and judges them
// in its original order, so a later read that fails first never replaces an earlier verdict.
export function together<T extends readonly Promise<unknown>[]>(...reads: T): T {
  for (const read of reads) read.catch(() => {});
  return reads;
}
