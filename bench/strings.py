def main():
    text = "\n".join(f"line {i} {i * 3}" for i in range(100000))
    total = 0
    for line in text.splitlines():
        total = total + int(line.split()[2])
    print(total)
    print(len(text))
main()
