def step(s, i):
    return s + i % 7
def main():
    i = 0
    s = 0
    while i < 10000000:
        s = step(s, i)
        i = i + 1
    print(s)
main()
