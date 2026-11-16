def is_open(x, y, size):
    return x >= 0 and y >= 0 and x < size and y < size and (x * 7 + y * 13) % 11 != 0

def main():
    size = 200
    queue = [(1, 1)]
    seen = {(1, 1)}
    head = 0
    while head < len(queue):
        x, y = queue[head]
        head = head + 1
        for nx, ny in [(x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)]:
            if is_open(nx, ny, size) and (nx, ny) not in seen:
                seen.add((nx, ny))
                queue.append((nx, ny))
    print(len(seen))
main()
