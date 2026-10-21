fn fizz_buzz(n: int): [string] {
  1..=n >> for i {
    if i % 3 == 0 && i % 5 == 0 { "FizzBuzz" }
    else i % 3 == 0 { "Fizz" }
    else i % 5 == 0 { "Buzz" }
    else { i >> string }
  }
}

fn fizz_buzz_alt(n: int): [string] {
 1..=n >> for i {
   "" -> mut out
   if i % 3 == 0 { "Fizz" => out }
   if i % 5 == 0 { out ++ "Buzz" => out }
   if out >> length == 0 { i >> string => out }
   
   out
 }
}

9 >> fizz_buzz >> for s { s >> print }
fizz_buzz_alt(9) >> for s { s >> print }
