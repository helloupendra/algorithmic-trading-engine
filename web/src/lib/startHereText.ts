/**
 * Every word "Start here" shows (pages/funds/StartHere*.tsx), in plain
 * English and in Hinglish (Hindi in the Roman alphabet). One object per
 * language with the same keys: the type below makes a missing key a compile
 * error, and startHereText.test.ts checks it again at run time.
 *
 * Written for someone new to money: short sentences, a term explained in
 * brackets the first time, every number said in words. Every sentence about
 * how a type grew or fell takes its numbers from the type's past figures
 * (TypeFacts); none is written in by hand. Education only: the strongest
 * wording is "fits you"; mutualFunds.test.ts scans this file for ranking and
 * advice words.
 */

import type { Debt, Emergency, Horizon, Reaction, StartTypeId } from './startHere'

export type Lang = 'en' | 'hi'

/**
 * A type's past figures, already written as text ("6.1%", "−37.9%"), for the
 * sentences that use them; null when not known, and a sentence whose figure
 * is null is left out.
 */
export interface TypeFacts {
  /** The middle fund's biggest fall since 2016 (the median of every fund's largest fall). */
  fall: string | null
  /** The middle fund's yearly growth over 10 years. */
  g10: string | null
  /** The same for a liquid fund and a Nifty 50 index fund, to compare with. */
  liquidG10: string | null
  niftyG10: string | null
  niftyFall: string | null
  /** The yearly cost of the funds listed, lowest and highest. */
  costLow: string | null
  costHigh: string | null
  /** Months from the typical fund's low to the day it was back at its old high. */
  backMonths: number | null
}

interface TypeText {
  /** "Nifty 50 index fund". */
  name: string
  /** Two or three reasons the type fits the answers; a reason whose figure is not known is null and left out. */
  why: (f: TypeFacts) => (string | null)[]
  /** One line on what can go wrong. */
  wrong: (f: TypeFacts) => string
}

const en = {
  title: 'Start here',
  intro: 'A few short questions. At the end you get a plan: how much to put in each month, and which kind of mutual fund fits each part.',
  language: 'Language',
  english: 'English',
  hinglish: 'Hinglish',
  questionOf: (n: number, of: number) => `Question ${n} of ${of}`,
  back: 'Back',
  next: 'Next',
  startAgain: 'Start again',
  print: 'Print or save as PDF',
  rupeesPerMonth: '₹ a month',
  typeAmount: 'Type an amount in rupees, like 50,000.',
  typeToGoOn: 'Type an amount to go on.',
  whyAsk: 'Why we ask:',

  q1: 'How much money comes into your bank each month?',
  q1Help: 'Your take-home pay or income, after tax. A rough number is fine.',
  q1Example: 'e.g. 50,000',
  q1Why: 'So we know how much is left each month.',
  q2: 'How much do you spend each month? Rent, food, EMIs, bills, everything.',
  q2Help: 'Add up everything that goes out in a normal month.',
  q2Example: 'e.g. 30,000',
  q2Why: 'So we know how much is left each month.',
  savesAbout: (x: string) => `So you save about ${x} a month.`,

  stopTitle: 'Right now nothing is left over to invest.',
  tinyTitle: (x: string) => `About ${x} is left each month. The smallest SIP most funds take is ₹500, so that is too little for a plan yet.`,
  stopLead: 'That is common, and it can change. Three ways to free up money:',
  stopSteps: [
    'Write down every rupee you spend for one month. Most people find one or two costs they can cut.',
    'Stop paying for what you rarely use: subscriptions, memberships, add-on plans.',
    'Clear costly loans first, like a credit card balance (18 to 40% a year). The interest you stop paying is left over every month after.',
  ],
  stopAgain: 'When ₹500 or more is left each month, come back and start again.',

  qDebt: "Do you have a credit card bill or personal loan that you can't pay off in full each month?",
  qDebtHelp: 'A home loan or a car loan does not count here.',
  qDebtWhy: 'A loan like this costs more each year than funds have grown, so clearing it comes first.',
  qDebtYes: 'Yes',
  qDebtNo: 'No',

  q3: 'Do you have money kept aside for emergencies, like a job loss or a hospital bill?',
  q3Why: 'Emergency money comes first. Without it, a job loss or a hospital bill forces you to take money out of your funds at a bad time.',
  q3None: 'None',
  q3Some: 'Some, less than 6 months of spending',
  q3Enough: '6 months of spending or more',

  qKept: 'About how much is kept aside?',
  qKeptHelp: 'Money in a savings account or a fixed deposit that you can take out any day.',
  qKeptExample: 'e.g. 50,000',
  qKeptWhy: 'So the plan counts only what is still missing.',

  q4: 'What is this money for, and when will you need it?',
  q4Why: 'The time decides the fund type: money needed soon must not be in shares.',
  q4NotReady:
    "Since you don't have 6 months of spending kept aside, half of what you can invest first builds your emergency money in a liquid fund. The next questions are for the other half.",
  q4Ready: 'Your emergency money is ready, so everything you can invest goes to your goal.',
  q4AllFirst:
    "Since you don't have 6 months of spending kept aside, all of what you can invest first builds your emergency money in a liquid fund (half of it would be under ₹500). The next questions are for after that.",
  q4Loan: 'Your loan comes first: most of what you can invest goes to it until it is cleared. The rest of the plan starts after that.',
  q4Within1: 'Within 1 year',
  q4Within1Example: 'A phone, a trip',
  q4OneToThree: '1 to 3 years',
  q4OneToThreeExample: 'A bike, a wedding',
  q4ThreeToFive: '3 to 5 years',
  q4ThreeToFiveExample: 'A down payment on a house',
  q4FivePlus: '5 years or more',
  q4FivePlusExample: "Retirement, a child's education",

  q5: 'Say you put in ₹1,00,000 and for a few months it shows ₹70,000. What would you do?',
  q5Why: 'This shows how much up-and-down you can live with; it decides the type for long-term money.',
  q5Out: 'Take my money out',
  q5Wait: 'Wait for it to come back',
  q5More: 'Put in more',

  soFarTitle: 'Your plan so far',
  soFarEmpty: 'Answer the questions and your plan fills in here.',
  soIncome: (x: string) => `Comes in: ${x}`,
  soLeft: (x: string) => `Left each month: ${x}`,
  soStop: (x: string) => `Left each month: ${x}, too little for a plan yet`,
  soLoan: (x: string) => `Loan first: ${x} a month`,
  soLoanStart: (x: string) => `Liquid fund meanwhile: ${x} a month`,
  soEmergency: (x: string, months: string) => `Emergency: ${x} a month for ${months}`,
  soEmergencyReady: 'Emergency: ready',
  soGoal: (x: string, type: string) => `Goal: ${x} a month → ${type}`,
  soBoth: (x: string) => `Emergency and goal: ${x} a month → Liquid fund`,

  chipsTitle: 'Your answers. Tap one to change it; the plan updates at once.',
  chipIncome: (x: string) => `Salary ${x}`,
  chipSpending: (x: string) => `Spending ${x}`,
  chipDebt: (x: string) => `Costly loan: ${x}`,
  chipEmergency: (x: string) => `Kept aside: ${x}`,
  chipKept: (x: string) => `Amount kept aside: ${x}`,
  chipHorizon: (x: string) => `Need it: ${x}`,
  chipReaction: (x: string) => `After a fall: ${x}`,
  chipEdit: 'Change',
  debtShort: { yes: 'yes', no: 'no' } satisfies Record<Debt, string>,
  emergencyShort: { none: 'none', some: 'some', enough: '6+ months' } satisfies Record<Emergency, string>,
  horizonShort: { 'within-1y': 'within 1 year', '1-3y': '1–3 years', '3-5y': '3–5 years', '5y-plus': '5+ years' } satisfies Record<Horizon, string>,
  reactionShort: { 'take-out': 'take it out', wait: 'wait', 'put-more': 'put in more' } satisfies Record<Reaction, string>,
  done: 'Done',
  needsAnswer: 'One more answer and your plan is ready:',

  planTitle: 'Your plan',
  planLead: (income: string, spending: string, saved: string) => `${income} comes in each month and ${spending} goes out, so about ${saved} is left.`,
  ruleTitle: 'How the amounts are worked out',
  ruleLines: [
    '20 out of every 100 rupees left over stay in your bank, for surprises in spending.',
    'The other 80 go into mutual funds, or first to a costly loan if you have one.',
    'Emergency money comes first: 6 months of spending, kept in a liquid fund. Until it is there, half of the 80 goes to it.',
    'No amount is under ₹500, the smallest SIP most funds take. All amounts are rounded to the nearest ₹100.',
  ],
  loanFirst: 'Pay this off first. It costs 18–40% a year, more than any fund has grown.',
  loanFastest: (type: string, pct: string) => `The fastest-growing type here, ${type}, grew ${pct} a year over 10 years (its middle fund).`,
  lineLoan: (amount: string) => `${amount} every month → your credit card bill or personal loan, until it is cleared.`,
  lineLoanStart: (amount: string) => `${amount} every month → Liquid fund, a small start on your emergency money.`,
  afterLoan: 'After the loan is cleared:',
  lineMinimum: 'Start with ₹500, the smallest SIP most funds take.',
  lineEmergency: (amount: string, target: string, months: string) =>
    `${amount} every month → Liquid fund (your emergency money), until it reaches ${target}, about ${months}.`,
  lineEmergencyHeld: (held: string, total: string) => `With the ${held} you already keep aside, that makes ${total}, 6 months of your spending.`,
  lineQuick: 'That is quick: your emergency money is there in under 3 months.',
  lineGoal: (amount: string, type: string) => `${amount} every month → ${type}.`,
  lineBoth: (amount: string) =>
    `${amount} every month → Liquid fund. It keeps your emergency money and the money you need within a year in one place.`,
  lineWithinYear: (amount: string) => `${amount} every month → Liquid fund (the money you need within a year).`,
  lineAfter: (amount: string, type: string) => `After that, put the full ${amount} in the ${type}.`,
  lineFillsPastGoal: 'Your emergency money will still be filling when this goal comes due; when the goal is done, start a new plan.',
  lineBank: (amount: string) => `${amount} every month stays in your bank, for surprises in spending.`,
  months: (n: number) => (n === 1 ? '1 month' : `${n} months`),
  /** A long wait in years: 420 months is "35 years"; under 3 years in months. */
  duration: (n: number) => (n < 36 ? (n === 1 ? '1 month' : `${n} months`) : `${Math.round(n / 12)} years`),

  forType: (type: string) => `About the ${type}`,
  whyTitle: 'Why this type',
  wrongTitle: 'What can go wrong',
  fallStory: (from: string, to: string, low: string) =>
    from === to
      ? `In ${to}, a typical fund of this type fell from ₹1,00,000 to ${low}.`
      : `From ${from} to ${to}, a typical fund of this type fell from ₹1,00,000 to ${low}.`,
  fallBack: (month: string) => `It was back by ${month}.`,
  fallBackDays: (days: number) => (days === 1 ? 'It was back the next day.' : `It was back ${days} days later.`),
  fallNotBack: (day: string) => `It was not back at ₹1,00,000 by ${day}.`,
  didTitle: 'How this type did',
  seeTypeDid: 'Why this type? See how it did',
  pastNote: 'Past, not promised.',
  middleFund: 'The middle fund: half the funds of this type did better than this, half did worse.',
  grewLine: (g5: string, g10: string) =>
    `Average yearly growth of the middle fund: ${g5} a year over the last 5 years, ${g10} over the last 10 years.`,
  middleHalf: (low: string, high: string, years: number) =>
    `The middle half of the funds grew between ${low} and ${high} a year over the last ${years} years.`,
  fellLine: (fall: string, since: string, funds: number, openBefore: string) =>
    `Its biggest fall from a high since ${since}: ${fall}. That is the middle of ${funds} funds of this type open since before ${openBefore}.`,
  notKnown: 'not known yet',
  noFigures: 'The past figures for this type are not worked out yet.',

  fundsTitle: 'Funds of this type',
  fundsRule: 'Listed by a fixed rule: Direct plan, Growth, at least 5 years old, no lock-in, lowest yearly cost first.',
  fundsNotPicks: 'The same rule lists every type. It is not a choice made for you: any fund here is the same kind of fund.',
  fundsCount: (shown: number, matching: number, all: number) =>
    `${shown} of the ${matching} funds that meet the rule (${all} funds of this type in all).`,
  colFund: 'Fund',
  colCost: 'Yearly cost',
  colGrowth: 'Average yearly growth, last 5 years',
  colAge: 'Age',
  lowestCost: 'Lowest cost',
  years: (n: number) => (n === 1 ? '1 year' : `${n} years`),
  noFunds: 'No fund of this type meets the rule yet.',
  termsTitle: 'Words used here',
  terms: [
    'Yearly cost (TER, total expense ratio): the part of your money the fund keeps each year to run itself. 0.20% is ₹20 a year on every ₹10,000.',
    'Direct plan: bought straight from the fund house, with no agent commission, so its yearly cost is lower than the "Regular" plan of the same fund.',
    'Growth: the fund keeps all its gains invested instead of paying them out to you.',
    'Average yearly growth (CAGR): the steady yearly rate that would turn the starting money into the end money.',
    'SIP (systematic investment plan): a fixed amount that goes from your bank into the fund on its own each month.',
  ],

  growTitle: 'What this could grow to',
  growLine: (type: string, years: string, value: string) =>
    `The money that goes into the ${type} could be about ${value} after ${years} (not promised).`,
  growPaid: (amount: string, months: string) => `${amount} a month for ${months}`,
  growThen: 'then',
  growHow: (paid: string, invested: string, rate: string, over: string, value: string) =>
    `How it is worked out: ${paid} puts in ${invested}. Each payment grows from the month it goes in, at ${rate} a year (the middle fund of this type over the last ${over}). Added up, that is about ${value}. Real growth goes up and down from year to year.`,
  growBand: (low: string, high: string) => `At the growth of the funds in the middle half of this type, it would be between ${low} and ${high}.`,
  growNoRate: 'The past growth of this type is not worked out yet, so no amount is shown.',
  growNotYet: (type: string, years: string) =>
    `In ${years}, nothing goes into the ${type} yet: your emergency money comes first. Slide to more years to see it grow.`,
  growSlider: 'Years',
  chartLabel: (type: string) => `What the money that goes into the ${type} could grow to, year by year`,
  chartLine: 'Line: at the middle fund’s past growth.',
  chartBandKey: 'Shaded: from the fund a quarter of the way up to the fund a quarter of the way down.',
  chartTipYear: (n: number) => (n === 1 ? 'After 1 year' : `After ${n} years`),
  chartTipMiddle: 'Middle fund',
  chartTipBand: 'Middle half',
  chartTipPut: 'Put in',
  chartTable: 'See the numbers',
  chartColYear: 'Year',

  replayTitle: 'What if you had started this plan earlier?',
  replayLead: 'Your plan, replayed on the real past prices (NAVs) of the first fund listed for each type that has that many years of prices.',
  replayAfterLoan: 'This is the plan for after the loan is cleared.',
  replayFunds: (names: string) => `Funds used: ${names}.`,
  replayAgo: (years: number, day: string) => `Started ${years} years ago (${day})`,
  replayLine: (put: string, today: string, day: string) => `Put in ${put}; worth ${today} on ${day}.`,
  replayLow: (day: string, put: string, worth: string) => `Lowest point along the way: on ${day} the ${put} put in by then was worth ${worth}.`,
  replayNeverBelow: 'It was never worth less than what had been put in by then.',
  replayNeverBelow100: 'It was never more than ₹100 below what had been put in by then.',
  replayNoFund: (years: number) => `No listed fund of this type has ${years} years of prices.`,
  replayNote: 'Past prices, not a promise. No exit load, stamp duty or tax counted.',
  replayLoading: 'Replaying on past prices…',

  startTitle: 'How to start',
  start1: "Open any SEBI-registered investing app, or the fund house's own website.",
  start2: 'Search the fund name, then choose "Direct" and "Growth".',
  start3: (sips: string) => `Start a monthly SIP of ${sips} on a date just after your salary arrives.`,
  startLoan: 'Until the loan is cleared, pay it each month first; then start the SIPs above.',
  and: 'and',
  inType: (amount: string, type: string) => `${amount} in a ${type}`,

  education: 'Education from AMFI/SEBI investor guidance and past data. Not personal advice.',
  sources: "Sources: AMFI investor education (mutualfundssahihai.com) and SEBI's categorisation of mutual fund schemes (6 Oct 2017).",
  loading: 'Loading the past figures…',

  types: {
    liquid: {
      name: 'Liquid fund',
      why: (f) => [
        'It lends money for up to 91 days to the government, banks and big companies.',
        f.fall ? `Since 2016 the biggest fall of its middle fund was ${f.fall}.` : 'You can usually get your money back the next working day.',
        'It fits money you need soon, and emergency money.',
      ],
      wrong: (f) =>
        f.g10 && f.niftyG10
          ? `It is built to keep money steady, not to grow it fast: over 10 years its middle fund grew ${f.g10} a year, against ${f.niftyG10} for a Nifty 50 index fund.`
          : 'It is built to keep money steady, not to grow it fast.',
    },
    'short-duration': {
      name: 'Short duration debt fund',
      why: (f) => [
        'It lends money for 1 to 3 years to the government, banks and companies.',
        f.g10 && f.liquidG10 ? `Over the last 10 years its middle fund grew ${f.g10} a year, against ${f.liquidG10} for a liquid fund.` : null,
        'It owns no shares, so a fall in the share market does not reach it.',
      ],
      wrong: () => 'When interest rates go up, its value can dip for some weeks or months.',
    },
    'conservative-hybrid': {
      name: 'Conservative hybrid fund',
      why: (f) => [
        'Most of the money (75 to 90 of every 100 rupees) is lent out as bonds; the rest is in shares.',
        f.fall && f.niftyFall
          ? `Since 2016 the biggest fall of its middle fund was ${f.fall}, against ${f.niftyFall} for a Nifty 50 index fund.`
          : null,
        'It fits a 3 to 5 year goal when a big fall would make you want your money out.',
      ],
      wrong: () => 'The share part can pull it down in a bad year for shares.',
    },
    'balanced-advantage': {
      name: 'Balanced advantage fund',
      why: (f) => [
        'It moves money between shares and bonds as prices change.',
        f.fall && f.niftyFall
          ? `Since 2016 the biggest fall of its middle fund was ${f.fall}, against ${f.niftyFall} for a Nifty 50 index fund.`
          : null,
        'It fits money you can leave alone for 3 years or more.',
      ],
      wrong: () => 'In a bad year for shares it still falls, and can stay down for months.',
    },
    'index-nifty-50': {
      name: 'Nifty 50 index fund',
      why: (f) => [
        "It owns India's 50 biggest companies, in the same mix as the Nifty 50 index.",
        f.costLow && f.costHigh
          ? `No fund manager picks shares, so it costs little to run: the funds listed here cost ${f.costLow} to ${f.costHigh} a year.`
          : 'No fund manager picks shares, so it costs little to run.',
        f.backMonths != null ? `After its biggest fall, its typical fund was back at its old high ${f.backMonths} months after the low.` : null,
      ],
      wrong: () => 'It rises and falls with the share market. Money taken out during a fall turns that fall into a real loss.',
    },
  } satisfies Record<StartTypeId, TypeText>,
}

export type StartText = typeof en

const hi: StartText = {
  title: 'Start here',
  intro:
    'Kuch chhote sawaal. Aakhir mein aapko ek plan milega: har mahine kitna daalna hai, aur kaun sa mutual fund kis hisse ke liye theek baithta hai.',
  language: 'Bhasha',
  english: 'English',
  hinglish: 'Hinglish',
  questionOf: (n: number, of: number) => `Sawaal ${n} / ${of}`,
  back: 'Peeche',
  next: 'Aage',
  startAgain: 'Phir se shuru karein',
  print: 'Print karein ya PDF save karein',
  rupeesPerMonth: '₹ har mahine',
  typeAmount: 'Rupaye mein amount likhiye, jaise 50,000.',
  typeToGoOn: 'Aage badhne ke liye amount likhiye.',
  whyAsk: 'Kyun pooch rahe hain:',

  q1: 'Har mahine aapke bank mein kitna paisa aata hai?',
  q1Help: 'Tax ke baad haath mein aane wali salary ya kamaai. Andaaza bhi chalega.',
  q1Example: 'jaise 50,000',
  q1Why: 'Taaki pata chale ki har mahine kitna bachta hai.',
  q2: 'Har mahine aap kitna kharch karte hain? Kiraya, khaana, EMI, bills, sab kuch.',
  q2Help: 'Ek normal mahine mein jo bhi paisa jaata hai, sab jodiye.',
  q2Example: 'jaise 30,000',
  q2Why: 'Taaki pata chale ki har mahine kitna bachta hai.',
  savesAbout: (x: string) => `Matlab aap har mahine lagbhag ${x} bachaate hain.`,

  stopTitle: 'Abhi invest karne ke liye kuch nahi bachta.',
  tinyTitle: (x: string) => `Har mahine lagbhag ${x} bachta hai. Zyaadatar funds ki sabse chhoti SIP ₹500 hai, isliye plan ke liye yeh abhi kam hai.`,
  stopLead: 'Aisa aksar hota hai, aur yeh badal sakta hai. Paisa bachaane ke teen tareeke:',
  stopSteps: [
    'Ek mahine tak har rupaye ka kharch likhiye. Zyaadatar logon ko ek-do kharche mil jaate hain jo kam ho sakte hain.',
    'Jo cheezein kam use hoti hain unka paisa band kijiye: subscriptions, memberships, add-on plans.',
    'Mehenge loan pehle chukaaiye, jaise credit card ka baaki paisa (saal ka 18 se 40%). Jo byaaj bachega, woh har mahine bachega.',
  ],
  stopAgain: 'Jab har mahine ₹500 ya usse zyada bachne lage, tab wapas aakar phir se shuru kijiye.',

  qDebt: 'Kya aapka koi credit card bill ya personal loan hai jo aap har mahine poora nahi chuka paate?',
  qDebtHelp: 'Home loan ya car loan yahan nahi gina jaata.',
  qDebtWhy: 'Aisa loan har saal funds ki badhat se zyada mehenga padta hai, isliye pehle use chukaana hai.',
  qDebtYes: 'Haan',
  qDebtNo: 'Nahi',

  q3: 'Kya aapke paas emergency ke liye paisa alag rakha hai, jaise naukri chhootne ya hospital ke bill ke liye?',
  q3Why: 'Emergency ka paisa sabse pehle. Iske bina naukri jaane ya hospital ke bill par aapko galat samay par funds se paisa nikaalna padta hai.',
  q3None: 'Bilkul nahi',
  q3Some: 'Thoda, 6 mahine ke kharch se kam',
  q3Enough: '6 mahine ke kharch jitna ya usse zyada',

  qKept: 'Lagbhag kitna paisa alag rakha hai?',
  qKeptHelp: 'Savings account ya FD ka woh paisa jo aap kisi bhi din nikaal sakte hain.',
  qKeptExample: 'jaise 50,000',
  qKeptWhy: 'Taaki plan sirf utna gine jitna abhi kam hai.',

  q4: 'Yeh paisa kis kaam ke liye hai, aur kab chahiye?',
  q4Why: 'Samay se fund ka type tay hota hai: jaldi chahiye wala paisa shares mein nahi hona chahiye.',
  q4NotReady:
    'Aapke paas 6 mahine ka kharcha alag nahi hai, isliye lagane layak paise ka aadha hissa pehle Liquid fund mein emergency paisa banayega. Agle sawaal baaki aadhe ke liye hain.',
  q4Ready: 'Aapka emergency paisa ready hai, isliye poora paisa aapke goal mein jayega.',
  q4AllFirst:
    'Aapke paas 6 mahine ka kharcha alag nahi hai, isliye lagane layak poora paisa pehle Liquid fund mein emergency paisa banayega (uska aadha ₹500 se kam hota). Agle sawaal uske baad ke liye hain.',
  q4Loan: 'Pehle aapka loan: lagane layak paise ka zyaadatar hissa use chukaane mein jayega. Baaki plan uske baad shuru hoga.',
  q4Within1: '1 saal ke andar',
  q4Within1Example: 'Phone, trip',
  q4OneToThree: '1 se 3 saal',
  q4OneToThreeExample: 'Bike, shaadi',
  q4ThreeToFive: '3 se 5 saal',
  q4ThreeToFiveExample: 'Ghar ka down payment',
  q4FivePlus: '5 saal ya usse zyada',
  q4FivePlusExample: 'Retirement, bachche ki padhaai',

  q5: 'Maan lijiye aapne ₹1,00,000 daale aur kuch mahine tak woh ₹70,000 dikhata hai. Aap kya karenge?',
  q5Why: 'Isse pata chalta hai ki aap kitna upar-neeche seh sakte hain; lambe samay ke paise ka type isi se tay hota hai.',
  q5Out: 'Paisa nikaal lena',
  q5Wait: 'Wapas aane ka intezaar karna',
  q5More: 'Aur paisa daalna',

  soFarTitle: 'Ab tak ka plan',
  soFarEmpty: 'Sawaalon ke jawaab dijiye, aapka plan yahan bharta jayega.',
  soIncome: (x: string) => `Aata hai: ${x}`,
  soLeft: (x: string) => `Har mahine bachta hai: ${x}`,
  soStop: (x: string) => `Har mahine bachta hai: ${x}, plan ke liye abhi kam`,
  soLoan: (x: string) => `Pehle loan: ${x} har mahine`,
  soLoanStart: (x: string) => `Tab tak Liquid fund: ${x} har mahine`,
  soEmergency: (x: string, months: string) => `Emergency: ${x} har mahine, ${months} tak`,
  soEmergencyReady: 'Emergency: ready',
  soGoal: (x: string, type: string) => `Goal: ${x} har mahine → ${type}`,
  soBoth: (x: string) => `Emergency aur goal: ${x} har mahine → Liquid fund`,

  chipsTitle: 'Aapke jawaab. Badalne ke liye kisi par tap kijiye; plan turant badal jayega.',
  chipIncome: (x: string) => `Salary ${x}`,
  chipSpending: (x: string) => `Kharch ${x}`,
  chipDebt: (x: string) => `Mehenga loan: ${x}`,
  chipEmergency: (x: string) => `Alag rakha paisa: ${x}`,
  chipKept: (x: string) => `Alag rakhi rakam: ${x}`,
  chipHorizon: (x: string) => `Kab chahiye: ${x}`,
  chipReaction: (x: string) => `Giraavat par: ${x}`,
  chipEdit: 'Badlein',
  debtShort: { yes: 'haan', no: 'nahi' },
  emergencyShort: { none: 'nahi', some: 'thoda', enough: '6+ mahine' },
  horizonShort: { 'within-1y': '1 saal ke andar', '1-3y': '1–3 saal', '3-5y': '3–5 saal', '5y-plus': '5+ saal' },
  reactionShort: { 'take-out': 'nikaal lena', wait: 'intezaar', 'put-more': 'aur daalna' },
  done: 'Ho gaya',
  needsAnswer: 'Bas ek jawaab aur, phir aapka plan ready:',

  planTitle: 'Aapka plan',
  planLead: (income: string, spending: string, saved: string) =>
    `Har mahine ${income} aata hai aur ${spending} kharch hota hai, to lagbhag ${saved} bachta hai.`,
  ruleTitle: 'Amount kaise nikaala gaya',
  ruleLines: [
    'Bache hue har 100 rupaye mein se 20 aapke bank mein rehte hain, achaanak kharch ke liye.',
    'Baaki 80 mutual funds mein jaate hain, ya agar mehenga loan hai to pehle us mein.',
    'Pehle emergency ka paisa: 6 mahine ka kharch, ek liquid fund mein. Jab tak woh poora na ho, 80 ka aadha usme jaata hai.',
    'Koi amount ₹500 se kam nahi, jo zyaadatar funds ki sabse chhoti SIP hai. Saare amount sabse paas ke ₹100 tak round kiye gaye hain.',
  ],
  loanFirst: 'Pehle ise chukaaiye. Yeh saal ka 18–40% padta hai, jo kisi bhi fund ki badhat se zyada hai.',
  loanFastest: (type: string, pct: string) => `Yahan sabse tez badhne wala type, ${type}, 10 saal mein ${pct} saalana badha (uska beech wala fund).`,
  lineLoan: (amount: string) => `${amount} har mahine → aapka credit card bill ya personal loan, jab tak woh chuk na jaaye.`,
  lineLoanStart: (amount: string) => `${amount} har mahine → Liquid fund, emergency paise ki chhoti shuruaat.`,
  afterLoan: 'Loan chukne ke baad:',
  lineMinimum: '₹500 se shuru kijiye, jo zyaadatar funds ki sabse chhoti SIP hai.',
  lineEmergency: (amount: string, target: string, months: string) =>
    `${amount} har mahine → Liquid fund (aapka emergency ka paisa), jab tak ${target} na ho jaaye, lagbhag ${months}.`,
  lineEmergencyHeld: (held: string, total: string) =>
    `Aapke paas pehle se rakhe ${held} ke saath yeh ${total} ho jaata hai, yaani 6 mahine ka kharch.`,
  lineQuick: 'Yeh jaldi ho jayega: aapka emergency paisa 3 mahine se kam mein poora ho jayega.',
  lineGoal: (amount: string, type: string) => `${amount} har mahine → ${type}.`,
  lineBoth: (amount: string) =>
    `${amount} har mahine → Liquid fund. Isme emergency ka paisa aur 1 saal ke andar chahiye wala paisa, dono ek jagah rehte hain.`,
  lineWithinYear: (amount: string) => `${amount} har mahine → Liquid fund (1 saal ke andar chahiye wala paisa).`,
  lineAfter: (amount: string, type: string) => `Uske baad poore ${amount} ${type} mein daaliye.`,
  lineFillsPastGoal: 'Jab yeh goal aayega, tab bhi aapka emergency paisa ban raha hoga; goal poora hone ke baad naya plan banaiye.',
  lineBank: (amount: string) => `${amount} har mahine aapke bank mein rehta hai, achaanak kharch ke liye.`,
  months: (n: number) => (n === 1 ? '1 mahina' : `${n} mahine`),
  duration: (n: number) => (n < 36 ? (n === 1 ? '1 mahina' : `${n} mahine`) : `${Math.round(n / 12)} saal`),

  forType: (type: string) => `${type} ke baare mein`,
  whyTitle: 'Yeh type kyun',
  wrongTitle: 'Kya galat ho sakta hai',
  fallStory: (from: string, to: string, low: string) =>
    from === to
      ? `${to} mein is type ka ek aam fund ₹1,00,000 se girkar ${low} par aa gaya.`
      : `${from} se ${to} ke beech is type ka ek aam fund ₹1,00,000 se girkar ${low} par aa gaya.`,
  fallBack: (month: string) => `${month} tak woh wapas aa gaya.`,
  fallBackDays: (days: number) => (days === 1 ? 'Agle hi din woh wapas aa gaya.' : `${days} din baad woh wapas aa gaya.`),
  fallNotBack: (day: string) => `${day} tak woh ₹1,00,000 par wapas nahi aaya.`,
  didTitle: 'Is type ne pehle kaisa kiya',
  seeTypeDid: 'Yeh type kyun? Dekhiye yeh kaisa raha',
  pastNote: 'Pichhla record hai, aage ka vaada nahi.',
  middleFund: 'Beech wala fund: is type ke aadhe funds ne isse behtar kiya, aadhon ne isse kam.',
  grewLine: (g5: string, g10: string) =>
    `Beech wale fund ki saalana average badhat: pichhle 5 saal mein ${g5} har saal, pichhle 10 saal mein ${g10}.`,
  middleHalf: (low: string, high: string, years: number) => `Beech ke aadhe funds pichhle ${years} saal mein ${low} se ${high} saalana badhe.`,
  fellLine: (fall: string, since: string, funds: number, openBefore: string) =>
    `${since} se ab tak kisi high se sabse badi giraavat: ${fall}. Yeh is type ke un ${funds} funds ka beech wala hai jo ${openBefore} se pehle khule the.`,
  notKnown: 'abhi pata nahi',
  noFigures: 'Is type ke pichhle aankde abhi nikaale nahi gaye hain.',

  fundsTitle: 'Is type ke funds',
  fundsRule: 'Ek tay niyam se list: Direct plan, Growth, kam se kam 5 saal purana, koi lock-in nahi, sabse kam saalana kharch pehle.',
  fundsNotPicks: 'Har type ki list isi niyam se banti hai. Yeh aapke liye chuna hua fund nahi hai: yahan ka har fund ek hi tarah ka fund hai.',
  fundsCount: (shown: number, matching: number, all: number) =>
    `Niyam par khare utarne wale ${matching} funds mein se ${shown} (is type ke kul ${all} funds).`,
  colFund: 'Fund',
  colCost: 'Saalana kharch',
  colGrowth: 'Saalana average badhat, pichhle 5 saal',
  colAge: 'Umar',
  lowestCost: 'Sabse kam kharch',
  years: (n: number) => (n === 1 ? '1 saal' : `${n} saal`),
  noFunds: 'Is type ka koi fund abhi is niyam par khara nahi utarta.',
  termsTitle: 'Yahan ke shabd',
  terms: [
    'Saalana kharch (TER, total expense ratio): fund apne kaam ke liye har saal aapke paise ka jo hissa rakhta hai. 0.20% matlab har ₹10,000 par ₹20 saal ka.',
    'Direct plan: seedha fund house se, bina agent commission ke, isliye iska saalana kharch usi fund ke "Regular" plan se kam hota hai.',
    'Growth: fund apna saara munaafa wapas invest karta hai, aapko baahar nahi deta.',
    'Saalana average badhat (CAGR): woh ek jaisi saalana dar jo shuru ke paise ko aakhri paise tak le jaaye.',
    'SIP (systematic investment plan): ek tay amount jo har mahine apne aap bank se fund mein jaata hai.',
  ],

  growTitle: 'Yeh kitna ban sakta hai',
  growLine: (type: string, years: string, value: string) =>
    `${type} mein jaane wala paisa ${years} baad lagbhag ${value} ban sakta hai (vaada nahi).`,
  growPaid: (amount: string, months: string) => `${months} tak ${amount} har mahine`,
  growThen: 'phir',
  growHow: (paid: string, invested: string, rate: string, over: string, value: string) =>
    `Kaise nikaala: ${paid}, yaani kul ${invested} daala gaya. Har kisht us mahine se ${rate} saalana dar par badhti hai (is type ke beech wale fund ki pichhle ${over} ki dar). Sab jodkar lagbhag ${value}. Asli badhat saal-dar-saal upar neeche hoti hai.`,
  growBand: (low: string, high: string) => `Is type ke beech ke aadhe funds ki badhat par yeh ${low} se ${high} ke beech hota.`,
  growNoRate: 'Is type ki pichhli badhat abhi nikaali nahi gayi hai, isliye koi amount nahi dikhaaya gaya.',
  growNotYet: (type: string, years: string) =>
    `${years} mein ${type} mein abhi kuch nahi jaata: pehle emergency ka paisa banta hai. Badhat dekhne ke liye zyada saal par slide kijiye.`,
  growSlider: 'Saal',
  chartLabel: (type: string) => `${type} mein jaane wala paisa saal-dar-saal kitna ban sakta hai`,
  chartLine: 'Line: beech wale fund ki pichhli badhat par.',
  chartBandKey: 'Chhaaya: neeche se ek-chauthaai wale fund se upar se ek-chauthaai wale fund tak.',
  chartTipYear: (n: number) => (n === 1 ? '1 saal baad' : `${n} saal baad`),
  chartTipMiddle: 'Beech wala fund',
  chartTipBand: 'Beech ke aadhe',
  chartTipPut: 'Daala gaya',
  chartTable: 'Aankde dekhiye',
  chartColYear: 'Saal',

  replayTitle: 'Agar aapne yeh plan pehle shuru kiya hota to?',
  replayLead:
    'Aapka plan, har type ke us pehle listed fund ki asli pichhli keemat (NAV) par dobara chalaaya gaya jiske paas utne saal ki keemat hai.',
  replayAfterLoan: 'Yeh loan chukne ke baad wala plan hai.',
  replayFunds: (names: string) => `Funds: ${names}.`,
  replayAgo: (years: number, day: string) => `${years} saal pehle shuru (${day})`,
  replayLine: (put: string, today: string, day: string) => `Daala ${put}; ${day} ko keemat ${today}.`,
  replayLow: (day: string, put: string, worth: string) => `Raaste ka sabse neecha point: ${day} ko tab tak daale gaye ${put} ki keemat ${worth} thi.`,
  replayNeverBelow: 'Iski keemat kabhi bhi tab tak daale gaye paise se kam nahi hui.',
  replayNeverBelow100: 'Iski keemat kabhi bhi tab tak daale gaye paise se ₹100 se zyada kam nahi hui.',
  replayNoFund: (years: number) => `Is type ke kisi listed fund ke paas ${years} saal ki keemat nahi hai.`,
  replayNote: 'Pichhli keemat, vaada nahi. Exit load, stamp duty ya tax nahi gina gaya.',
  replayLoading: 'Pichhli keemat par chalaaya ja raha hai…',

  startTitle: 'Shuru kaise karein',
  start1: 'Koi bhi SEBI-registered investing app kholiye, ya fund house ki apni website.',
  start2: 'Fund ka naam search kijiye, phir "Direct" aur "Growth" chuniye.',
  start3: (sips: string) => `${sips} ki monthly SIP shuru kijiye, salary aane ke theek baad ki kisi taareekh par.`,
  startLoan: 'Jab tak loan na chuke, har mahine pehle use bhariye; phir upar wali SIPs shuru kijiye.',
  and: 'aur',
  inType: (amount: string, type: string) => `${type} mein ${amount}`,

  education: 'AMFI/SEBI ki investor guidance aur pichhle data par aadhaarit jaankari. Personal advice nahi.',
  sources: 'Sources: AMFI investor education (mutualfundssahihai.com) aur SEBI ka mutual fund schemes ka categorisation (6 Oct 2017).',
  loading: 'Pichhle aankde aa rahe hain…',

  types: {
    liquid: {
      name: 'Liquid fund',
      why: (f) => [
        'Yeh 91 din tak ke liye sarkaar, banks aur badi companies ko paisa udhaar deta hai.',
        f.fall ? `2016 se iske beech wale fund ki sabse badi giraavat ${f.fall} rahi.` : 'Aksar agle working day paisa wapas mil jaata hai.',
        'Jaldi chahiye wale paise aur emergency ke paise ke liye theek baithta hai.',
      ],
      wrong: (f) =>
        f.g10 && f.niftyG10
          ? `Yeh paisa sambhaal kar rakhne ke liye bana hai, tezi se badhaane ke liye nahi: 10 saal mein iska beech wala fund ${f.g10} saalana badha, Nifty 50 index fund ${f.niftyG10}.`
          : 'Yeh paisa sambhaal kar rakhne ke liye bana hai, tezi se badhaane ke liye nahi.',
    },
    'short-duration': {
      name: 'Short duration debt fund',
      why: (f) => [
        'Yeh 1 se 3 saal ke liye sarkaar, banks aur companies ko paisa udhaar deta hai.',
        f.g10 && f.liquidG10 ? `Pichhle 10 saal mein iska beech wala fund ${f.g10} saalana badha, liquid fund ${f.liquidG10}.` : null,
        'Isme shares nahi hote, isliye share market ki giraavat isse nahi chhooti.',
      ],
      wrong: () => 'Jab interest rates badhte hain, iski value kuch hafte ya mahine neeche ja sakti hai.',
    },
    'conservative-hybrid': {
      name: 'Conservative hybrid fund',
      why: (f) => [
        'Zyaadatar paisa (har 100 rupaye mein 75 se 90) bonds mein udhaar diya jaata hai; baaki shares mein.',
        f.fall && f.niftyFall ? `2016 se iske beech wale fund ki sabse badi giraavat ${f.fall} rahi, Nifty 50 index fund ki ${f.niftyFall}.` : null,
        '3 se 5 saal ke goal ke liye theek baithta hai jab badi giraavat dekhkar aap paisa nikaalna chahenge.',
      ],
      wrong: () => 'Shares ke bure saal mein share wala hissa ise neeche kheench sakta hai.',
    },
    'balanced-advantage': {
      name: 'Balanced advantage fund',
      why: (f) => [
        'Yeh keematon ke hisaab se paisa shares aur bonds ke beech badalta rehta hai.',
        f.fall && f.niftyFall ? `2016 se iske beech wale fund ki sabse badi giraavat ${f.fall} rahi, Nifty 50 index fund ki ${f.niftyFall}.` : null,
        '3 saal ya usse zyada ke liye chhode ja sakne wale paise ke liye theek baithta hai.',
      ],
      wrong: () => 'Shares ke bure saal mein yeh phir bhi girta hai, aur kai mahine neeche reh sakta hai.',
    },
    'index-nifty-50': {
      name: 'Nifty 50 index fund',
      why: (f) => [
        'Yeh Bharat ki 50 sabse badi companies ka maalik hai, bilkul Nifty 50 index ke mix mein.',
        f.costLow && f.costHigh
          ? `Koi fund manager shares nahi chunta, isliye ise chalaana sasta hai: yahan list kiye funds ka kharch ${f.costLow} se ${f.costHigh} saalana hai.`
          : 'Koi fund manager shares nahi chunta, isliye ise chalaana sasta hai.',
        f.backMonths != null
          ? `Sabse badi giraavat ke baad iska aam fund neeche ke point se ${f.backMonths} mahine mein purane high par wapas aa gaya.`
          : null,
      ],
      wrong: () => 'Yeh share market ke saath upar-neeche hota hai. Giraavat ke samay nikaala gaya paisa us giraavat ko asli nuksaan bana deta hai.',
    },
  },
}

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']
const SHORT_MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

/** "2019-07-01" → "July 2019"; the text as it came when it is not a date. */
export function monthYear(isoDate: string): string {
  const m = /^(\d{4})-(\d{2})/.exec(isoDate)
  const month = m ? MONTHS[Number(m[2]) - 1] : undefined
  return m && month ? `${month} ${m[1]}` : isoDate
}

/** "2020-03-23" → "Mar 2020". */
export function shortMonthYear(isoDate: string): string {
  const m = /^(\d{4})-(\d{2})/.exec(isoDate)
  const month = m ? SHORT_MONTHS[Number(m[2]) - 1] : undefined
  return m && month ? `${month} ${m[1]}` : isoDate
}

/** Whole months from one day to a later one, a part month counted as one ("2020-03-23" to "2020-11-05" is 8). */
export function monthsBetween(from: string, to: string): number {
  const a = new Date(`${from}T00:00:00Z`)
  const b = new Date(`${to}T00:00:00Z`)
  const whole = (b.getUTCFullYear() - a.getUTCFullYear()) * 12 + (b.getUTCMonth() - a.getUTCMonth())
  return Math.max(0, b.getUTCDate() > a.getUTCDate() ? whole + 1 : whole)
}

export const START_TEXT: Record<Lang, StartText> = { en, hi }
