import { createInterface } from "node:readline"

const input = createInterface({ input: process.stdin })
for await (const line of input) {
    switch (JSON.parse(line).action) {
        case "start":
            console.log(JSON.stringify({ event: "started" }))
            break
        case "status":
            console.log(JSON.stringify({ event: "status", ready: true }))
            break
        case "quit":
        case "stop":
            input.close()
            process.exit(0)
    }
}
