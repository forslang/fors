def main():
    seed = 1
    numbers = []
    for _ in range(200000):
        seed = (seed * 1103515245 + 12345) % 2147483648
        numbers.append(seed)
    ordered = sorted(numbers)
    print(ordered[0])
    print(ordered[-1])
main()
