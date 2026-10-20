fn fizz_buzz(n: int): [string] {
  1..=n >> for i {
    if i % 3 == 0 && i % 5 == 0 { "FizzBuzz" }
    else i % 3 == 0 { "Fizz" }
    else i % 5 == 0 { "Buzz" }
    else { i >> string }
  }
}

9 >> fizz_buzz >> for s { s >> print }
fizz_buzz(9) >> for s { s >> print }
