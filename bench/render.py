class Person:
    __slots__ = ("id", "name", "email", "age", "active")

    def __init__(self, id, name, email, age, active):
        self.id = id
        self.name = name
        self.email = email
        self.age = age
        self.active = active


def escape(text):
    return text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def row(person):
    status = "yes" if person.active else "no"
    return (f"<tr><td>{person.id}</td><td>{escape(person.name)}</td><td>{escape(person.email)}</td>"
            f"<td>{person.age}</td><td>{status}</td></tr>")


def main():
    people = []
    for i in range(200000):
        name = f"Person {i} & <co>" if i % 10 == 0 else f"Person {i}"
        people.append(Person(i, name, f"person{i}@example.com", 20 + i % 50, i % 3 != 0))
    rows = []
    for person in people:
        if not person.active or person.age < 25:
            continue
        rows.append(row(person))
    page = "<table>\n" + "\n".join(rows) + "\n</table>"
    print(len(rows))
    print(len(page))


main()
