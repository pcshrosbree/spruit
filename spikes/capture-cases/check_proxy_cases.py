"""Check the cases in testdata/proxy/ against decision 0101, points 7 to 10 and 14, and decision 0109: whether Spruit goes
through a proxy, and through which one.

Usage: python3 spikes/capture-cases/check_proxy_cases.py [FOLDER]

It reads no environment and opens no connection.
"""

import ipaddress
import json
import pathlib
import re
import sys

FOLDER = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "proxy"
PROXIES = ("https_proxy", "HTTPS_PROXY", "all_proxy", "ALL_PROXY")
LISTS = ("no_proxy", "NO_PROXY")
# Other tools read these. Spruit does not, so a case may have them, and nothing may follow. Any other name in a case is
# taken for a slip of the pen.
OTHERS = ("http_proxy", "HTTP_PROXY")
PART = "[A-Za-z0-9_](?:[A-Za-z0-9_-]*[A-Za-z0-9_])?"
NAME = re.compile(rf"{PART}(?:\.{PART})*\.?")
# Numbers alone are an address or nothing (0109, point 4).
NUMBER = "(?:0[xX][0-9A-Fa-f]+|[0-9]+)"
NUMBERS = re.compile(rf"{NUMBER}(?:\.{NUMBER})*\.?")
PORT = re.compile("[1-9][0-9]{0,4}")
KEYS = {"name", "description", "wrong_library", "proxy", "variables", "host", "expected"}


def address(text):
    """The IP address that this text is, or None. A zone is no part of one (0109, points 2, 3, 6 and 10)."""
    if "%" in text:
        return None
    try:
        return ipaddress.ip_address(text)
    except ValueError:
        return None


def is_name(text):
    return bool(NAME.fullmatch(text)) and not NUMBERS.fullmatch(text)


def covers(entry, host):
    """Whether one entry of the list stands for this host."""
    entry = entry.strip(" ")
    if entry == "*":
        return True
    here, there = address(host), address(entry)
    if here or there:
        # An IPv4 address and an IPv6 one are never the same, also if one is written inside the other.
        return here == there
    name = entry.removeprefix(".")
    # The check comes before the change of case: lower() makes an ASCII letter of some others, such as the Kelvin sign.
    small, mine = name.lower(), host.lower()
    return is_name(name) and (mine == small or mine.endswith("." + small))


def proxy_at(text):
    """The proxy that this address names, or None if it is refused."""
    found = re.fullmatch(r"[Hh][Tt][Tt][Pp]://(\[[^\]]*\]|[^:/]*)(?::([^/]*))?/?", text)
    if not found:
        return None
    host, port = found.groups()
    if port is not None and not (PORT.fullmatch(port) and int(port) <= 65535):
        return None
    if host.startswith("["):
        inside = address(host[1:-1])
        if not inside or inside.version != 6:
            return None
        host = str(inside)
    elif not address(host) and not is_name(host):
        return None
    return {"host": host.lower(), "port": int(port or 80)}


def choose(case):
    """What has to come out."""
    setting, variables, host = case["proxy"], case.get("variables", {}), case["host"]
    if setting == "none":
        return "directly"
    if setting != "from_environment":
        found = proxy_at(setting["at"])
        return {"proxy": found} if found else {"refused": "Proxy"}
    first = next((name for name in PROXIES if variables.get(name)), None)
    if first is None:
        return "directly"
    listed = next((variables[name] for name in LISTS if variables.get(name)), "")
    if any(covers(entry, host) for entry in listed.split(",")):
        return "directly"
    value = variables[first]
    # In a variable, and only there, the scheme may be left out (0109, point 1).
    found = proxy_at(value if "://" in value else "http://" + value)
    return {"proxy": found} if found else {"refused": first}


def plain(result):
    """The result in the form in which two are compared: a name in small letters, an IPv6 address by its value."""
    if not isinstance(result, dict) or "proxy" not in result:
        return result
    host = result["proxy"]["host"]
    return {"proxy": {**result["proxy"], "host": address(host) or host.lower()}}


def fault(case):
    """What is wrong with a case."""
    if not KEYS - {"variables"} <= set(case) <= KEYS:
        return "its keys are not the ones that the README names"
    if not set(case.get("variables", {})) <= {*PROXIES, *LISTS, *OTHERS}:
        return "it has a variable that is not listed here"
    if not (case["proxy"] in ("from_environment", "none") or set(case["proxy"]) == {"at"}):
        return "its setting is not one that the README names"
    expected = case["expected"]
    proxy = expected.get("proxy") if isinstance(expected, dict) else None
    if proxy and not (address(proxy["host"]) or is_name(proxy["host"])):
        return "the host of the expected proxy is neither a name nor an address"
    found = choose(case)
    return None if plain(found) == plain(expected) else f"expected should be {found}"


def main():
    folder = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else FOLDER
    cases = json.loads((folder / "cases.json").read_text(encoding="utf-8"))
    names = [case["name"] for case in cases]
    wrong = 0
    if not cases or len(set(names)) != len(names):
        wrong += 1
        print("no case, or two with the same name")
    for case in cases:
        if why := fault(case):
            wrong += 1
            print(f"{case['name']}: {why}")
    print(f"{len(cases)} cases of the choice of a proxy, {wrong} wrong")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
