def main():
    xs = []
    for i in range(1000000):
        if i % 3 == 0:
            xs.append(i * 2)
    print(len(xs))
main()
