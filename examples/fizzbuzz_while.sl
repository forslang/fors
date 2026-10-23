1 -> mut i
15 -> n
while i <= n {
    if i % 3 == 0 && i % 5 == 0 { "FizzBuzz" }
    else i % 3 == 0 { "Fizz" }
    else i % 5 == 0 { "Buzz" }
    else { i } >> print

    i + 1 => i
}
