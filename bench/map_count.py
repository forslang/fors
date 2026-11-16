def main():
    seed = 1
    counts = {}
    i = 0
    while i < 200000:
        seed = (seed * 1103515245 + 12345) % 2147483648
        word = f"w{seed % 5000}"
        counts[word] = counts.get(word, 0) + 1
        i = i + 1
    print(len(counts))
    print(counts.get("w42", 0))
main()
