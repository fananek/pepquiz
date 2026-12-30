export type AcceptedAnswerDelimiter = ',' | ';' | '|' | '/' | '•';

export interface AcceptedAnswerLineIssue {
  lineIndex: number;
  original: string;
  parts: string[];
  delimiters: AcceptedAnswerDelimiter[];
}

export interface AcceptedAnswersAnalysis {
  hasIssue: boolean;
  delimiters: AcceptedAnswerDelimiter[];
  issues: AcceptedAnswerLineIssue[];
  suggestedVariants: string[];
}

function stripDiacriticsLower(value: string): string {
  return value
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .toLowerCase()
    .replace(/\s+/g, ' ')
    .trim();
}

function isDigit(ch: string | undefined): boolean {
  return ch !== undefined && ch >= '0' && ch <= '9';
}

function isWhitespace(ch: string | undefined): boolean {
  return ch !== undefined && /\s/.test(ch);
}

/**
 * Checks whether the delimiter at `idx` in `line` is already part of `correctAnswer`
 * (e.g. "Marečku, podejte mi pero" vs correctAnswer "Marečku, podejte mi pero! (1976)",
 * or "AC/DC" vs correctAnswer "AC/DC") so legitimate punctuation inside the answer
 * itself never triggers a false positive.
 */
function delimiterMatchesCorrectAnswer(
  line: string,
  idx: number,
  delim: AcceptedAnswerDelimiter,
  normalizedCorrectAnswer: string
): boolean {
  if (!normalizedCorrectAnswer) return false;

  const before = line.slice(0, idx).trimEnd();
  const after = line.slice(idx + 1).trimStart();
  const leftWordMatch = before.match(/[\p{L}\p{N}]+$/u);
  const rightWordMatch = after.match(/^[\p{L}\p{N}]+/u);
  if (!leftWordMatch || !rightWordMatch) return false;

  const leftWord = stripDiacriticsLower(leftWordMatch[0]);
  const rightWord = stripDiacriticsLower(rightWordMatch[0]);
  if (!leftWord || !rightWord) return false;

  return (
    normalizedCorrectAnswer.includes(`${leftWord}${delim}${rightWord}`) ||
    normalizedCorrectAnswer.includes(`${leftWord}${delim} ${rightWord}`) ||
    normalizedCorrectAnswer.includes(`${leftWord} ${delim} ${rightWord}`)
  );
}

function splitSuspiciousLine(
  rawLine: string,
  normalizedCorrectAnswer: string
): { parts: string[]; delimiters: AcceptedAnswerDelimiter[] } {
  const trimmed = rawLine.trim();
  if (!trimmed) return { parts: [], delimiters: [] };

  // If the whole line is literally a substring of the canonical correctAnswer (e.g. "Já, robot"),
  // keep it untouched.
  const normTrimmed = stripDiacriticsLower(trimmed);
  if (normalizedCorrectAnswer && normalizedCorrectAnswer.includes(normTrimmed)) {
    return { parts: [trimmed], delimiters: [] };
  }

  const splitPoints: Array<{ index: number; delim: AcceptedAnswerDelimiter }> = [];

  for (let i = 0; i < trimmed.length; i++) {
    const ch = trimmed[i];
    const prev = trimmed[i - 1];
    const next = trimmed[i + 1];

    if (ch === ';' || ch === '|' || ch === '•') {
      if (!delimiterMatchesCorrectAnswer(trimmed, i, ch, normalizedCorrectAnswer)) {
        splitPoints.push({ index: i, delim: ch });
      }
      continue;
    }

    if (ch === ',') {
      // Never split Czech decimal numbers like "3,14" or "1,5" (digit,digit with no space)
      if (isDigit(prev) && isDigit(next)) {
        continue;
      }
      if (!delimiterMatchesCorrectAnswer(trimmed, i, ',', normalizedCorrectAnswer)) {
        splitPoints.push({ index: i, delim: ',' });
      }
      continue;
    }

    if (ch === '/') {
      const spacedSlash = isWhitespace(prev) && isWhitespace(next);
      // Unspaced slash between full words (>= 3 letters on both sides, e.g. "Praha/Prague"),
      // skipping dates ("17/11/1989"), fractions ("1/2"), units ("km/h"), and short codes ("AC/DC").
      const leftSlice = trimmed.slice(0, i);
      const rightSlice = trimmed.slice(i + 1);
      const wordSlash = /\p{L}{3,}$/u.test(leftSlice) && /^\p{L}{3,}/u.test(rightSlice);

      if ((spacedSlash || wordSlash) && !delimiterMatchesCorrectAnswer(trimmed, i, '/', normalizedCorrectAnswer)) {
        splitPoints.push({ index: i, delim: '/' });
      }
    }
  }

  if (splitPoints.length === 0) {
    return { parts: [trimmed], delimiters: [] };
  }

  const parts: string[] = [];
  let start = 0;
  for (const pt of splitPoints) {
    const segment = trimmed.slice(start, pt.index).trim();
    if (segment) parts.push(segment);
    start = pt.index + 1;
  }
  const tail = trimmed.slice(start).trim();
  if (tail) parts.push(tail);

  if (parts.length < 2) {
    return { parts: [trimmed], delimiters: [] };
  }

  const delimiters = Array.from(new Set(splitPoints.map((pt) => pt.delim)));
  return { parts, delimiters };
}

/**
 * Inspects TextInput acceptedAnswers (one variant per line) and detects lines that appear
 * to combine multiple variants using inline delimiters (`,`, `;`, `/`, `|`, `•`), producing
 * a deduplicated one-per-line reformatting suggestion.
 */
export function analyzeAcceptedAnswers(
  acceptedAnswers: string[] | null | undefined,
  correctAnswer?: string | null
): AcceptedAnswersAnalysis {
  const lines = acceptedAnswers ?? [];
  const normalizedCorrectAnswer = correctAnswer ? stripDiacriticsLower(correctAnswer) : '';

  const issues: AcceptedAnswerLineIssue[] = [];
  const allDelimiters = new Set<AcceptedAnswerDelimiter>();
  const expanded: string[] = [];

  lines.forEach((rawLine, lineIndex) => {
    const trimmed = rawLine.trim();
    if (!trimmed) return;

    const { parts, delimiters } = splitSuspiciousLine(trimmed, normalizedCorrectAnswer);
    if (delimiters.length > 0 && parts.length >= 2) {
      issues.push({
        lineIndex,
        original: trimmed,
        parts,
        delimiters
      });
      delimiters.forEach((d) => allDelimiters.add(d));
      expanded.push(...parts);
    } else {
      expanded.push(trimmed);
    }
  });

  // Deduplicate case-insensitively while preserving original casing & order
  const seen = new Set<string>();
  const suggestedVariants: string[] = [];
  for (const item of expanded) {
    const key = item.trim().toLowerCase();
    if (!key || seen.has(key)) continue;
    seen.add(key);
    suggestedVariants.push(item.trim());
  }

  return {
    hasIssue: issues.length > 0,
    delimiters: Array.from(allDelimiters),
    issues,
    suggestedVariants
  };
}

export function formatDelimitersList(
  delimiters: AcceptedAnswerDelimiter[],
  lang: 'cs' | 'en' = 'cs'
): string {
  const labels: Record<AcceptedAnswerDelimiter, { cs: string; en: string }> = {
    ',': { cs: 'čárkou (,)', en: 'comma (,)' },
    ';': { cs: 'středníkem (;)', en: 'semicolon (;)' },
    '/': { cs: 'lomítkem (/)', en: 'slash (/)' },
    '|': { cs: 'svislítkem (|)', en: 'pipe (|)' },
    '•': { cs: 'odrážkou (•)', en: 'bullet (•)' }
  };
  return delimiters.map((d) => labels[d][lang]).join(lang === 'cs' ? ' / ' : ' / ');
}
