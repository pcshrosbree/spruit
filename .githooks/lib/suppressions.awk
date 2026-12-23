# Checks the suppressions in C# files; repo-check.sh says what it wants of them. POSIX awk, for every platform.
# It reads lines, not C#: it does not know a block comment or a string from code, does not follow #if, and does not look up a
# constant. The rule must be a literal; a constant's name passes as the reason. For approved uses of the three attributes
# checked below, disable RS0030 with `#pragma`.

function fault(file, line, text) {
    printf "%s:%d: %s\n", file, line, text
    bad = 1
}

# What stands between the parenthesis before `text` and the one that closes it, strings read whole.
function arguments(text,    i, c, depth, quoted) {
    for (i = 1; i <= length(text); i++) {
        c = substr(text, i, 1)
        if (quoted) {
            if (c == "\\") i++
            else if (c == "\"") quoted = 0
        }
        else if (c == "\"") quoted = 1
        else if (c == "(") depth++
        else if (c == ")" && depth-- == 0) return substr(text, 1, i - 1)
    }
    return text
}

# Every SuppressMessage in the file just read. An attribute can go over several lines.
function attributes(    found, args, line) {
    line = 1
    while (match(code, /(^|[^A-Za-z0-9_])SuppressMessage(Attribute)?[ \t\n]*\(/)) {
        found = substr(code, 1, RSTART + RLENGTH - 1)
        code = substr(code, RSTART + RLENGTH)
        line += gsub(/\n/, "", found)
        args = arguments(code)
        if (args !~ /^[^"]*"[^"]*"[ \t\n]*,[^",]*"[A-Za-z]+[0-9]+/)
            fault(file, line, "SuppressMessage names no rule")
        # The reason is a string, of any form, or the name of a constant, whose text is not looked at.
        if (args !~ /Justification[ \t\n]*=[ \t\n]*([$@]*"[^"]*[^" \t][^"]*"|[A-Za-z_])/ || args ~ /Justification[ \t\n]*=[ \t\n]*[Ss]tring\.Empty/)
            fault(file, line, "SuppressMessage has no Justification")
    }
    code = ""
}

FNR == 1 {
    attributes()
    file = FILENAME
    allowed = 0
    sub(/^\357\273\277/, "")
}

{ sub(/\r$/, "") }

/^[ \t]*#[ \t]*pragma[ \t]+warning[ \t]+(disable|restore)/ {
    disable = ($0 ~ /^[ \t]*#[ \t]*pragma[ \t]+warning[ \t]+disable/)
    reason = rules = $0
    sub(/^[ \t]*#[ \t]*pragma[ \t]+warning[ \t]+(disable|restore)/, "", rules)
    sub(/\/\/.*/, "", rules)
    gsub(/[ \t]/, "", rules)
    if (disable && rules !~ /^[A-Za-z]*[0-9]+(,[A-Za-z]*[0-9]+)*$/)
        fault(FILENAME, FNR, "a disabled warning needs its rule")
    if (disable && reason !~ /\/\/[ \t]*[^ \t]/)
        fault(FILENAME, FNR, "a disabled warning needs its reason, after //")
    # Without rules, it is for all of them.
    if (rules == "" || ("," rules ",") ~ /,RS0030,/)
        allowed = disable
    $0 = ""
}

# A comment, or a line of one.
/^[ \t]*\/\// { $0 = "" }

FILENAME ~ /^dotnet\/src\// && !allowed && /(^|[,:[])[ \t]*([A-Za-z0-9_]+\.)*(UnsafeAccessor(Type)?|SkipLocalsInit)(Attribute)?[ \t]*([](,]|$)/ {
    fault(FILENAME, FNR, "this attribute is forbidden in a library (dotnet/src/BannedSymbols.txt)")
}

{ code = code $0 "\n" }

END {
    attributes()
    exit bad
}
