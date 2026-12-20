---
title: Syntax & Types
description: Culture-invariant literals, operators, Tier-1 types, and built-in functions.
---

## Culture-Invariant Literals

NetCalc's grammar is strictly culture-invariant (independent of `CultureInfo.CurrentCulture`):

- **Numbers**: `42`, `3.14159`, `1.5e-3`, `9007199254740993` (exact `Int64` preserved beyond $2^{53}$). Decimal separator is always `.`.
- **Booleans**: `true`, `false`
- **Strings**: `'single-quoted'` or `"double-quoted"` with escape sequences (`\n`, `\r`, `\t`, `\\`, `\'`, `\"`, `\uXXXX`)
- **Null**: `null`
- **Built-in constants**: `pi`, `e`, `tau` (can be shadowed by variables or disabled via `MathCompileOptions.UseBuiltInConstants`)

## Operators & Precedence

From lowest to highest precedence:

1. Ternary conditional: `cond ? whenTrue : whenFalse`
2. Null-coalescing: `a ?? b`
3. Logical OR: `||`, `or`
4. Logical XOR: `xor`
5. Logical AND: `&&`, `and`
6. Equality & membership: `==`, `=`, `!=`, `<>`, `in`
7. Relational: `<`, `<=`, `>`, `>=`
8. Additive: `+` (arithmetic, string concatenation, date + duration), `-` (arithmetic, date difference)
9. Multiplicative: `*`, `/`, `%`
10. Exponentiation (right-associative): `^`, `**`
11. Unary: `+`, `-`, `!`, `not`

## Built-in Functions

- **Math (native IR / direct libm)**: `sqrt`, `abs`, `floor`, `ceil`/`ceiling`, `trunc`/`truncate`, `min`, `max`, `clamp`, `sin`, `cos`, `tan`, `asin`, `acos`, `atan`, `sinh`, `cosh`, `tanh`, `exp`, `ln`/`log`, `log10`, `log2`, `pow`, `atan2`, `round`, `sign`, `cbrt`, `hypot`, `if`, `coalesce`
- **Strings**: `len`/`length`, `toLower`, `toUpper`, `trim`, `contains`, `startsWith`, `endsWith`, `substring`, `replace`, `indexOf`, `concat`
- **Dates & Durations**: `date('2026-12-19')`, `datetime('2026-12-19T10:30:00Z')`, `duration('30d')` (supports `d`, `h`, `m`, `s`, `ms`), `now()`, `today()`, `year`, `month`, `day`, `hour`, `minute`, `second`, `addDays`, `addHours`, `addMinutes`, `addSeconds`, `totalDays`, `totalHours`, `totalMinutes`, `totalSeconds`
- **Null & Membership**: `isNull(x)`, `coalesce(a, b, ...)`, `x in (a, b, c)`
