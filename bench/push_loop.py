def main():
    items = []
    i = 0
    while i < 100000:
        items.append(i)
        i = i + 1
    print(len(items))
main()
