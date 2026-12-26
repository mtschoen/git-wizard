"""Evaluate the subset of Gitea workflow expressions that ci.yml uses, for contract tests."""

import re

_EXPRESSION_TOKEN = re.compile(r"\s+|==|!=|&&|\|\||[()]|'[^']*'|[A-Za-z0-9_.-]+")


def _expression_tokens(source):
    tokens, position = [], 0
    for match in _EXPRESSION_TOKEN.finditer(source):
        if match.start() != position:
            raise ValueError(f"Unrecognized token at {position}")
        position = match.end()
        if not match.group().isspace():
            tokens.append(match.group())
    if position != len(source):
        raise ValueError(f"Unrecognized token at {position}")
    return tokens


def evaluate(source, context):
    """Value of one expression; `context` maps each dotted name to its string value.

    `&&` and `||` return an operand, as in the workflow language, so
    `condition && 'a' || 'b'` yields a string.
    """
    tokens, index = _expression_tokens(source), 0

    def primary():
        nonlocal index
        if index >= len(tokens):
            raise ValueError("Unexpected end of expression")
        token = tokens[index]
        index += 1
        if token == "(":
            value = parse(2)
            if index >= len(tokens) or tokens[index] != ")":
                raise ValueError("Expected closing parenthesis")
            index += 1
            return value
        if len(token) >= 2 and token[0] == "'" and token[-1] == "'":
            return token[1:-1]
        if token in context:
            return context[token]
        raise ValueError(f"Unexpected token or unknown context: {token}")

    def parse(level):
        nonlocal index
        left = primary() if level == 0 else parse(level - 1)
        if level == 0:
            if index < len(tokens) and tokens[index] in ("==", "!="):
                operator = tokens[index]
                index += 1
                right = primary()
                return (left == right) if operator == "==" else (left != right)
            return left
        operator = "&&" if level == 1 else "||"
        while index < len(tokens) and tokens[index] == operator:
            index += 1
            right = parse(level - 1)
            left = (left and right) if operator == "&&" else (left or right)
        return left

    result = parse(2)
    if index != len(tokens):
        raise ValueError("Trailing tokens")
    return result
