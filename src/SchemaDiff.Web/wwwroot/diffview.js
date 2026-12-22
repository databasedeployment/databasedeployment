'use strict';

// Pure helpers of the definitions panel: T-SQL highlighting and line alignment of two texts.
// Nothing here touches the page, so the functions can be reasoned about in isolation.

const escHtml = (s) => String(s ?? '').replace(/[&<>"']/g, (c) =>
  ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

// ================= T-SQL highlighting =================

const SQL_KEYWORDS = new Set(('ADD ALL ALTER AND ANY APPLY AS ASC AFTER AUTHORIZATION BEGIN BETWEEN BREAK BY ' +
  'CASCADE CASE CATCH CHECK CLOSE CLUSTERED COLLATE COLUMN COMMIT CONSTRAINT CONTINUE CREATE CROSS CURSOR ' +
  'DEALLOCATE DECLARE DEFAULT DELETE DENY DESC DISABLE DISTINCT DROP ELSE ENABLE END EXCEPT EXEC EXECUTE EXISTS ' +
  'FETCH FILLFACTOR FOR FOREIGN FROM FULL FUNCTION GO GOTO GRANT GROUP HAVING IDENTITY IF IN INCLUDE INDEX INNER ' +
  'INSERT INSTEAD INTERSECT INTO IS JOIN KEY LEFT LIKE MERGE NOCHECK NOCOUNT NONCLUSTERED NOT NULL OF OFF ON OPEN ' +
  'OPTION OR ORDER OUTER OUTPUT OVER PERSISTED PIVOT PRIMARY PRINT PROC PROCEDURE RAISERROR READONLY REFERENCES ' +
  'RETURN RETURNS REVOKE RIGHT ROLLBACK ROWGUIDCOL SCHEMA SCHEMABINDING SELECT SEQUENCE SET SYNONYM TABLE THEN ' +
  'THROW TOP TRAN TRANSACTION TRIGGER TRUNCATE TRY TYPE UNION UNIQUE UNPIVOT UPDATE USE VALUES VIEW WHEN WHERE ' +
  'WHILE WITH XACT_ABORT').split(' '));

const SQL_TYPES = new Set(('BIGINT BINARY BIT CHAR DATE DATETIME DATETIME2 DATETIMEOFFSET DECIMAL FLOAT GEOGRAPHY ' +
  'GEOMETRY HIERARCHYID IMAGE INT MONEY NCHAR NTEXT NUMERIC NVARCHAR REAL ROWVERSION SMALLDATETIME SMALLINT ' +
  'SMALLMONEY SQL_VARIANT SYSNAME TEXT TIME TIMESTAMP TINYINT UNIQUEIDENTIFIER VARBINARY VARCHAR XML MAX').split(' '));

const SQL_FUNCTIONS = new Set(('ABS AVG CAST CEILING CHARINDEX CHECKSUM COALESCE COL_LENGTH CONCAT CONVERT COUNT ' +
  'DATEADD DATEDIFF DATENAME DATEPART DB_ID DB_NAME FLOOR FORMAT GETDATE GETUTCDATE ISNULL LEFT LEN LOWER LTRIM ' +
  'MAX MIN NEWID NEWSEQUENTIALID NULLIF OBJECT_ID OBJECT_NAME REPLACE ROUND ROW_NUMBER RTRIM SCHEMA_NAME ' +
  'SCOPE_IDENTITY STRING_AGG STUFF SUBSTRING SUM SUSER_SNAME SYSDATETIME SYSUTCDATETIME TRIM TRY_CAST ' +
  'TRY_CONVERT UPPER').split(' '));

const sqlTag = (cls, text) => `<span class="t-${cls}">${escHtml(text)}</span>`;

/**
 * Highlights T-SQL line by line and returns one HTML string per line. A block comment that spans
 * lines carries its state to the next line, a per line highlighter would break inside it.
 */
function highlightLines(lines) {
  let inBlockComment = false;

  return lines.map((line) => {
    let out = '';
    let i = 0;

    while (i < line.length) {
      if (inBlockComment) {
        const end = line.indexOf('*/', i);
        if (end === -1) { out += sqlTag('cmt', line.slice(i)); break; }
        out += sqlTag('cmt', line.slice(i, end + 2));
        i = end + 2;
        inBlockComment = false;
        continue;
      }

      const rest = line.slice(i);
      let match;

      if ((match = /^--.*/.exec(rest))) { out += sqlTag('cmt', match[0]); break; }

      if (rest.startsWith('/*')) {
        const end = line.indexOf('*/', i + 2);
        if (end === -1) { out += sqlTag('cmt', rest); inBlockComment = true; break; }
        out += sqlTag('cmt', line.slice(i, end + 2));
        i = end + 2;
        continue;
      }

      if ((match = /^N?'(?:''|[^'])*'?/.exec(rest))) { out += sqlTag('str', match[0]); i += match[0].length; continue; }
      if ((match = /^\[[^\]]*\]?/.exec(rest))) { out += sqlTag('id', match[0]); i += match[0].length; continue; }
      if ((match = /^@@?[A-Za-z_]\w*/.exec(rest))) { out += sqlTag('var', match[0]); i += match[0].length; continue; }
      if ((match = /^(?:0x[0-9A-Fa-f]+|\d+(?:\.\d+)?)/.exec(rest))) { out += sqlTag('num', match[0]); i += match[0].length; continue; }

      if ((match = /^[A-Za-z_]\w*/.exec(rest))) {
        const upper = match[0].toUpperCase();
        const cls = SQL_KEYWORDS.has(upper) ? 'kw'
          : SQL_TYPES.has(upper) ? 'typ'
          : SQL_FUNCTIONS.has(upper) ? 'fn' : null;
        out += cls ? sqlTag(cls, match[0]) : escHtml(match[0]);
        i += match[0].length;
        continue;
      }

      if ((match = /^\s+/.exec(rest))) { out += escHtml(match[0]); i += match[0].length; continue; }

      out += sqlTag('op', line[i]);
      i += 1;
    }

    return out;
  });
}

// ================= line alignment =================

/**
 * Aligns two texts line by line for the side by side view. Returns rows of
 * { type: 'same' | 'diff', left, right, leftNo, rightNo }, where a missing side is null.
 *
 * Lines are matched after collapsing whitespace and ignoring a trailing comma, so that a column
 * added at the end of a table (which gives the line before it a comma) or a changed alignment does
 * not mark every line as different. The displayed text is always the original line.
 */
function alignLines(a, b) {
  const A = a.split('\n');
  const B = b.split('\n');
  const norm = (s) => (s ?? '').replace(/\s+/g, ' ').trim().replace(/,$/, '');
  const An = A.map(norm);
  const Bn = B.map(norm);

  // The common head and tail are matched directly, only the changed middle goes to the diff.
  let p = 0;
  while (p < A.length && p < B.length && An[p] === Bn[p]) p++;
  let ea = A.length;
  let eb = B.length;
  while (ea > p && eb > p && An[ea - 1] === Bn[eb - 1]) { ea--; eb--; }

  const rows = [];
  let leftNo = 0;
  let rightNo = 0;
  for (let i = 0; i < p; i++) rows.push({ type: 'same', left: A[i], right: B[i], leftNo: ++leftNo, rightNo: ++rightNo });

  for (const r of alignMiddle(A.slice(p, ea), B.slice(p, eb), An.slice(p, ea), Bn.slice(p, eb)))
    rows.push({
      type: r.type, left: r.left, right: r.right,
      leftNo: r.left !== null ? ++leftNo : null, rightNo: r.right !== null ? ++rightNo : null,
    });

  for (let k = 0; ea + k < A.length; k++)
    rows.push({ type: 'same', left: A[ea + k], right: B[eb + k], leftNo: ++leftNo, rightNo: ++rightNo });

  return rows;
}

/** Start rows of the blocks of consecutive different lines, the stops of next and previous. */
function hunkStarts(rows) {
  const starts = [];
  for (let i = 0; i < rows.length; i++)
    if (rows[i].type !== 'same' && (i === 0 || rows[i - 1].type === 'same')) starts.push(i);
  return starts;
}

// Myers aligns the middle part. Deleted and added lines of one block are paired side by side. When
// the texts are almost entirely different the edit script would be too long, and the lines are
// shown by position, which then marks nearly every line anyway.
function alignMiddle(A, B, An, Bn) {
  if (A.length === 0 && B.length === 0) return [];

  const ops = myersOps(An, Bn, 2000);
  if (ops === null) {
    const out = [];
    for (let i = 0; i < Math.max(A.length, B.length); i++)
      out.push({
        type: (An[i] ?? null) === (Bn[i] ?? null) ? 'same' : 'diff',
        left: i < A.length ? A[i] : null,
        right: i < B.length ? B[i] : null,
      });
    return out;
  }

  const out = [];
  let k = 0;
  while (k < ops.length) {
    if (ops[k].t === 'same') { out.push({ type: 'same', left: A[ops[k].x], right: B[ops[k].y] }); k++; continue; }
    const dels = [];
    const adds = [];
    while (k < ops.length && ops[k].t !== 'same') {
      if (ops[k].t === 'del') dels.push(A[ops[k].x]); else adds.push(B[ops[k].y]);
      k++;
    }
    for (let n = 0; n < Math.max(dels.length, adds.length); n++)
      out.push({ type: 'diff', left: n < dels.length ? dels[n] : null, right: n < adds.length ? adds[n] : null });
  }
  return out;
}

/** Greedy Myers shortest edit script. Returns { t: 'same' | 'del' | 'add', x, y } in order, or null past the cap. */
function myersOps(A, B, cap) {
  const N = A.length;
  const M = B.length;
  if (N === 0 && M === 0) return [];
  const MAX = N + M;
  const limit = Math.min(MAX, cap);
  const offset = MAX;
  const v = new Int32Array(2 * MAX + 2);
  const trace = [];
  let found = -1;

  for (let d = 0; d <= limit && found < 0; d++) {
    trace.push(v.slice());
    for (let k = -d; k <= d; k += 2) {
      let x = (k === -d || (k !== d && v[offset + k - 1] < v[offset + k + 1]))
        ? v[offset + k + 1]
        : v[offset + k - 1] + 1;
      let y = x - k;
      while (x < N && y < M && A[x] === B[y]) { x++; y++; }
      v[offset + k] = x;
      if (x >= N && y >= M) { found = d; break; }
    }
  }
  if (found < 0) return null;

  const ops = [];
  let x = N;
  let y = M;
  for (let d = found; d > 0; d--) {
    const prev = trace[d];
    const k = x - y;
    const prevK = (k === -d || (k !== d && prev[offset + k - 1] < prev[offset + k + 1])) ? k + 1 : k - 1;
    const prevX = prev[offset + prevK];
    const prevY = prevX - prevK;
    while (x > prevX && y > prevY) { x--; y--; ops.push({ t: 'same', x, y }); }
    if (x === prevX) { y--; ops.push({ t: 'add', x, y }); } else { x--; ops.push({ t: 'del', x, y }); }
  }
  while (x > 0 && y > 0) { x--; y--; ops.push({ t: 'same', x, y }); }
  while (x > 0) { x--; ops.push({ t: 'del', x, y }); }
  while (y > 0) { y--; ops.push({ t: 'add', x, y }); }
  return ops.reverse();
}

// Available to node for a quick check of the alignment outside the browser.
if (typeof module !== 'undefined') module.exports = { alignLines, hunkStarts, highlightLines, myersOps };
